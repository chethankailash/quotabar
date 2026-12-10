// QuotaBar GNOME Shell extension.
//
// Presentation only (AR-02): every number comes from `quotabar status --json`. The extension
// never talks to a provider, never reads credentials and opens no network connection.
//
// Refresh policy (NF-02):
//   - Claude: a file monitor on the QuotaBar state directory picks up each new sample the
//     Claude Code statusLine hook writes; the extension then asks the CLI for Claude only.
//   - Codex: full status every 120 s, plus when the menu opens (the CLI itself caches Codex
//     reads for 30 s and backs off after failures).
//   - Countdowns tick locally every second while the menu is open (ME-03).

import GObject from 'gi://GObject';
import GLib from 'gi://GLib';
import Gio from 'gi://Gio';
import St from 'gi://St';
import Clutter from 'gi://Clutter';

import {Extension} from 'resource:///org/gnome/shell/extensions/extension.js';
import * as Main from 'resource:///org/gnome/shell/ui/main.js';
import * as PanelMenu from 'resource:///org/gnome/shell/ui/panelMenu.js';
import * as PopupMenu from 'resource:///org/gnome/shell/ui/popupMenu.js';

import {
    PROVIDERS, ORDER, LEVEL_GRADIENTS, GradientBar,
    nowSeconds, formatDuration, formatPercent, level, capitalize, deriveProvider, tightestWindow,
    logoIcon, label, wrappingLabel, guiMessage, formatClock, releaseClockSettings, statusPill,
} from './common.js';
import {DesktopWidget} from './desktopWidget.js';

Gio._promisify(Gio.Subprocess.prototype, 'communicate_utf8_async');

const POLL_SECONDS = 120;
const MENU_OPEN_MIN_GAP_SECONDS = 30;
const CLAUDE_DEBOUNCE_MS = 400;

// ---------------------------------------------------------------------------------------
// Indicator

const QuotaBarIndicator = GObject.registerClass(
class QuotaBarIndicator extends PanelMenu.Button {
    _init(extension) {
        super._init(0.5, 'QuotaBar', false);
        this._ext = extension;
        this._report = null;
        this._lastFullFetch = 0;
        this._lastSuccess = 0;
        this._fetching = false;
        this._error = null;
        this._cancellable = new Gio.Cancellable();
        this._sources = new Set();
        this._tickId = 0;
        this._claudeDebounceId = 0;
        this._tickers = [];

        this._bin = this._findCli();

        // Panel: [logo] 88%  [logo] 58%
        this._panelBox = new St.BoxLayout({style_class: 'qb-panel-box'});
        this.add_child(this._panelBox);
        this._panelItems = {};
        for (const id of ORDER) {
            const item = new St.BoxLayout({style_class: 'qb-panel-item', visible: false});
            const pct = label('–', 'qb-panel-pct');
            item.add_child(logoIcon(this._ext.path, id, 'qb-panel-logo'));
            item.add_child(pct);
            this._panelBox.add_child(item);
            this._panelItems[id] = {item, pct};
        }
        this._panelFallback = label('QuotaBar', 'qb-panel-pct');
        this._panelBox.add_child(this._panelFallback);

        // Menu: one non-reactive item holding our own layout.
        this.menu.box.add_style_class_name('qb-menu-box');
        const holder = new PopupMenu.PopupBaseMenuItem({
            reactive: false,
            can_focus: false,
            style_class: 'qb-holder',
        });
        this._root = new St.BoxLayout({orientation: Clutter.Orientation.VERTICAL, style_class: 'qb-root', x_expand: true});
        holder.add_child(this._root);
        this.menu.addMenuItem(holder);

        this._buildHeader();
        this._cards = new St.BoxLayout({orientation: Clutter.Orientation.VERTICAL, style_class: 'qb-cards'});
        this._root.add_child(this._cards);

        // Desktop widget controls.
        this._settings = extension.getSettings();
        this.menu.addMenuItem(new PopupMenu.PopupSeparatorMenuItem());
        this._widgetSwitch = new PopupMenu.PopupSwitchMenuItem('Show on desktop',
            this._settings.get_boolean('desktop-widget'));
        this._widgetSwitch.connect('toggled', (_item, on) => this._settings.set_boolean('desktop-widget', on));
        this.menu.addMenuItem(this._widgetSwitch);
        this._detailSwitch = new PopupMenu.PopupSwitchMenuItem('Detailed desktop layout',
            this._settings.get_string('widget-layout') === 'detailed');
        this._detailSwitch.connect('toggled', (_item, on) =>
            this._settings.set_string('widget-layout', on ? 'detailed' : 'compact'));
        this.menu.addMenuItem(this._detailSwitch);
        this._settingsIds = [
            this._settings.connect('changed::desktop-widget', () => this._syncWidget()),
            this._settings.connect('changed::widget-layout', () =>
                this._detailSwitch.setToggleState(this._settings.get_string('widget-layout') === 'detailed')),
        ];
        this._widget = null;
        this._syncWidget();

        this.menu.connect('open-state-changed', (_menu, open) => {
            if (open) {
                this._render();
                this._startTicking();
                if (nowSeconds() - this._lastFullFetch >= MENU_OPEN_MIN_GAP_SECONDS)
                    this._fetch({});
            } else {
                this._stopTicking();
            }
        });

        this._watchStateDir();
        this._addSource(GLib.timeout_add_seconds(GLib.PRIORITY_DEFAULT, POLL_SECONDS, () => {
            this._fetch({});
            return GLib.SOURCE_CONTINUE;
        }));
        // Re-evaluate staleness in the panel without spawning anything.
        this._addSource(GLib.timeout_add_seconds(GLib.PRIORITY_DEFAULT, 30, () => {
            this._renderPanel();
            return GLib.SOURCE_CONTINUE;
        }));

        this._render();
        this._fetch({});
    }

    _addSource(id) {
        this._sources.add(id);
        return id;
    }

    _findCli() {
        const candidates = [
            GLib.find_program_in_path('quotabar'),
            GLib.build_filenamev([GLib.get_home_dir(), '.local', 'bin', 'quotabar']),
            GLib.build_filenamev([GLib.get_home_dir(), '.cargo', 'bin', 'quotabar']),
        ];
        return candidates.find(p => p && GLib.file_test(p, GLib.FileTest.IS_EXECUTABLE)) ?? null;
    }

    _stateDir() {
        return GLib.getenv('QUOTABAR_STATE_DIR') ??
            GLib.build_filenamev([GLib.get_user_state_dir(), 'quotabar']);
    }

    _watchStateDir() {
        try {
            const dir = Gio.File.new_for_path(this._stateDir());
            this._monitor = dir.monitor_directory(Gio.FileMonitorFlags.WATCH_MOVES, this._cancellable);
            this._monitor.connect('changed', (_m, file, other) => {
                const names = [file?.get_basename(), other?.get_basename()];
                if (!names.includes('claude.json'))
                    return;
                if (this._claudeDebounceId)
                    return;
                this._claudeDebounceId = GLib.timeout_add(GLib.PRIORITY_DEFAULT, CLAUDE_DEBOUNCE_MS, () => {
                    this._sources.delete(this._claudeDebounceId);
                    this._claudeDebounceId = 0;
                    this._fetch({providers: ['claude']});
                    return GLib.SOURCE_REMOVE;
                });
                this._addSource(this._claudeDebounceId);
            });
        } catch (e) {
            // No state directory yet: the 120 s poll still works.
            this._monitor = null;
        }
    }

    async _fetch({providers = null, refresh = false}) {
        if (!this._bin) {
            this._error = 'QuotaBar CLI not found. Put `quotabar` in ~/.local/bin.';
            this._render();
            return;
        }
        const partial = providers !== null;
        if (!partial) {
            if (this._fetching)
                return;
            this._fetching = true;
            this._lastFullFetch = nowSeconds();
            this._renderHeader();
        }
        const argv = [this._bin, 'status', '--json'];
        if (partial)
            argv.push('--provider', providers[0]);
        if (refresh)
            argv.push('--refresh');
        try {
            const proc = Gio.Subprocess.new(argv,
                Gio.SubprocessFlags.STDOUT_PIPE | Gio.SubprocessFlags.STDERR_SILENCE);
            const [stdout] = await proc.communicate_utf8_async(null, this._cancellable);
            const report = JSON.parse(stdout);
            if (!Array.isArray(report?.providers))
                throw new Error('unexpected output');
            this._merge(report, partial);
            this._error = null;
            this._lastSuccess = nowSeconds();
        } catch (e) {
            if (e.matches?.(Gio.IOErrorEnum, Gio.IOErrorEnum.CANCELLED))
                return;
            this._error = 'Could not read QuotaBar status.';
        } finally {
            if (!partial)
                this._fetching = false;
        }
        this._render();
    }

    _merge(report, partial) {
        if (!partial || !this._report) {
            this._report = report;
            return;
        }
        const byId = new Map(this._report.providers.map(p => [p.provider, p]));
        for (const p of report.providers)
            byId.set(p.provider, p);
        this._report = {...report, providers: ORDER.filter(id => byId.has(id)).map(id => byId.get(id))};
    }

    _providers() {
        const now = nowSeconds();
        return (this._report?.providers ?? [])
            .filter(p => PROVIDERS[p.provider] && p.state !== 'not_installed')
            .map(p => deriveProvider(p, now));
    }

    // ---- rendering ------------------------------------------------------------------

    _render() {
        this._renderPanel();
        this._renderHeader();
        if (this.menu.isOpen || !this._cardsBuilt)
            this._renderCards();
        this._widget?.update(this._report?.providers ?? []);
    }

    _syncWidget() {
        const on = this._settings.get_boolean('desktop-widget');
        this._widgetSwitch.setToggleState(on);
        this._detailSwitch.visible = on;
        if (on && !this._widget) {
            this._widget = new DesktopWidget({
                extensionPath: this._ext.path,
                settings: this._settings,
                onRefresh: () => this._fetch({refresh: true}),
            });
            this._widget.update(this._report?.providers ?? []);
        } else if (!on && this._widget) {
            this._widget.destroy();
            this._widget = null;
        }
    }

    _renderPanel() {
        const providers = this._providers();
        const spoken = [];
        for (const id of ORDER) {
            const {item, pct} = this._panelItems[id];
            const p = providers.find(x => x.provider === id);
            item.visible = !!p;
            if (!p)
                continue;
            const tight = tightestWindow(p.windows);
            for (const c of ['qb-level-ok', 'qb-level-warn', 'qb-level-crit'])
                pct.remove_style_class_name(c);
            if (tight) {
                pct.text = formatPercent(tight.remaining);
                pct.add_style_class_name(`qb-level-${level(tight.remaining)}`);
                spoken.push(`${PROVIDERS[id].name} ${formatPercent(tight.remaining)} left`);
            } else {
                pct.text = p.state === 'unauthorized' ? '!' : '–';
                spoken.push(`${PROVIDERS[id].name} unavailable`);
            }
            const quiet = ['stale', 'unauthorized', 'error'].includes(p.state) || tight?.pending;
            item.opacity = quiet ? 150 : 255;
        }
        this._panelFallback.visible = providers.length === 0;
        this._panelFallback.text = this._error ? 'QuotaBar !' : 'QuotaBar';
        this.accessible_name = spoken.length ? `QuotaBar: ${spoken.join(', ')}` : 'QuotaBar';
    }

    _buildHeader() {
        const header = new St.BoxLayout({style_class: 'qb-header'});
        const titles = new St.BoxLayout({orientation: Clutter.Orientation.VERTICAL, x_expand: true});
        titles.add_child(label('Usage limits', 'qb-title'));
        this._subtitle = label('', 'qb-subtitle');
        titles.add_child(this._subtitle);
        header.add_child(titles);

        this._refreshButton = new St.Button({
            style_class: 'qb-icon-button',
            can_focus: true,
            track_hover: true,
            accessible_name: 'Refresh now',
            y_align: Clutter.ActorAlign.CENTER,
            child: new St.Icon({icon_name: 'view-refresh-symbolic', style_class: 'qb-refresh-icon'}),
        });
        this._refreshButton.connect('clicked', () => this._fetch({refresh: true}));
        header.add_child(this._refreshButton);
        this._root.add_child(header);
    }

    _renderHeader() {
        if (!this._subtitle)
            return;
        this._refreshButton.reactive = !this._fetching;
        this._refreshButton.opacity = this._fetching ? 120 : 255;
        if (this._fetching && !this._report)
            this._subtitle.text = 'Loading…';
        else if (this._error)
            this._subtitle.text = this._error;
        else if (this._lastSuccess)
            this._subtitle.text = `Checked ${formatDuration(nowSeconds() - this._lastSuccess)} ago`;
        else
            this._subtitle.text = 'Waiting for data…';
    }

    _renderCards() {
        this._cardsBuilt = true;
        this._tickers = [];
        this._cards.destroy_all_children();
        const providers = this._providers();

        if (providers.length === 0) {
            const empty = new St.BoxLayout({orientation: Clutter.Orientation.VERTICAL, style_class: 'qb-card qb-card-empty'});
            empty.add_child(wrappingLabel(this._error ?? 'No providers found.', 'qb-message'));
            empty.add_child(wrappingLabel('Install Claude Code or Codex, then run `quotabar setup claude`.', 'qb-caption'));
            this._cards.add_child(empty);
            return;
        }
        for (const p of providers)
            this._cards.add_child(this._buildCard(p));
    }

    _buildCard(p) {
        const meta = PROVIDERS[p.provider];
        const card = new St.BoxLayout({
            orientation: Clutter.Orientation.VERTICAL,
            style_class: `qb-card qb-card-${p.provider}`,
        });

        // Header: logo tile, name + subtitle, status pill.
        const head = new St.BoxLayout({style_class: 'qb-card-head'});
        const tile = new St.Bin({style_class: `qb-logo-tile qb-logo-tile-${p.provider}`, y_align: Clutter.ActorAlign.CENTER});
        tile.set_child(logoIcon(this._ext.path, p.provider, 'qb-card-logo'));
        head.add_child(tile);

        const names = new St.BoxLayout({orientation: Clutter.Orientation.VERTICAL, x_expand: true, y_align: Clutter.ActorAlign.CENTER});
        const nameRow = new St.BoxLayout({style_class: 'qb-name-row'});
        nameRow.add_child(label(meta.name, 'qb-card-title'));
        if (p.plan)
            nameRow.add_child(label(capitalize(p.plan), 'qb-plan'));
        names.add_child(nameRow);
        names.add_child(label(meta.via, 'qb-card-sub'));
        head.add_child(names);

        const pill = label('', 'qb-pill');
        head.add_child(pill);
        const updatePill = () => {
            const [text, kind] = statusPill(deriveProvider(p, nowSeconds()));
            pill.text = text;
            pill.style_class = `qb-pill qb-pill-${kind}`;
        };
        updatePill();
        this._tickers.push(updatePill);
        card.add_child(head);

        // One block per window.
        for (const w of p.windows)
            card.add_child(this._buildWindow(p, w));

        // Messages: provider message first, then the idle hint for Claude.
        const message = guiMessage(p);
        if (message)
            card.add_child(wrappingLabel(message, 'qb-message'));
        else if (p.state === 'stale' && meta.idleHint)
            card.add_child(wrappingLabel(meta.idleHint, 'qb-caption'));

        // Footer link to the provider's official usage page (UX-04).
        const footer = new St.BoxLayout({style_class: 'qb-card-foot'});
        footer.add_child(new St.Widget({x_expand: true}));
        const link = new St.Button({
            style_class: 'qb-link',
            can_focus: true,
            track_hover: true,
            label: 'Usage settings ↗',
            accessible_name: `Open ${meta.name} usage settings in the browser`,
        });
        link.connect('clicked', () => {
            this.menu.close();
            Gio.AppInfo.launch_default_for_uri(meta.usageUrl, null);
        });
        footer.add_child(link);
        card.add_child(footer);
        return card;
    }

    _buildWindow(p, w) {
        const meta = PROVIDERS[p.provider];
        const box = new St.BoxLayout({orientation: Clutter.Orientation.VERTICAL, style_class: 'qb-window'});

        const top = new St.BoxLayout({style_class: 'qb-window-top'});
        top.add_child(label(w.label, 'qb-window-label', {x_expand: true, y_align: Clutter.ActorAlign.END}));
        const pct = label(formatPercent(w.remaining), 'qb-window-pct', {y_align: Clutter.ActorAlign.END});
        const lvl = level(w.remaining);
        if (lvl !== 'ok')
            pct.add_style_class_name(`qb-level-${lvl}`);
        top.add_child(pct);
        top.add_child(label('left', 'qb-window-left', {y_align: Clutter.ActorAlign.END}));
        box.add_child(top);

        const bar = new GradientBar();
        bar.setValue(w.remaining / 100, LEVEL_GRADIENTS[lvl] ?? meta.gradient,
            w.pending || ['unauthorized', 'error'].includes(p.state));
        box.add_child(bar);

        const bottom = new St.BoxLayout({style_class: 'qb-window-bottom'});
        const resetLabel = label('', 'qb-reset', {x_expand: true});
        const countdown = label('', 'qb-countdown');
        bottom.add_child(resetLabel);
        bottom.add_child(countdown);
        box.add_child(bottom);

        const update = () => {
            const now = nowSeconds();
            if (w.resets_at == null) {
                resetLabel.text = 'Reset time unavailable';
                countdown.text = '';
            } else if (w.resets_at <= now) {
                resetLabel.text = 'Reset pending — awaiting fresh data';
                countdown.text = '';
            } else {
                resetLabel.text = `Resets ${formatClock(w.resets_at, now)}`;
                countdown.text = `in ${formatDuration(w.resets_at - now)}`;
            }
        };
        update();
        this._tickers.push(update);
        box.accessible_name = `${meta.name} ${w.label}: ${formatPercent(w.remaining)} left`;
        return box;
    }

    _startTicking() {
        if (this._tickId)
            return;
        this._tickId = this._addSource(GLib.timeout_add_seconds(GLib.PRIORITY_DEFAULT, 1, () => {
            for (const t of this._tickers)
                t();
            this._renderHeader();
            return GLib.SOURCE_CONTINUE;
        }));
    }

    _stopTicking() {
        if (!this._tickId)
            return;
        GLib.source_remove(this._tickId);
        this._sources.delete(this._tickId);
        this._tickId = 0;
    }

    destroy() {
        this._cancellable.cancel();
        for (const id of this._sources)
            GLib.source_remove(id);
        this._sources.clear();
        this._tickId = 0;
        this._claudeDebounceId = 0;
        this._monitor?.cancel();
        this._monitor = null;
        releaseClockSettings();
        this._tickers = [];
        for (const id of this._settingsIds)
            this._settings.disconnect(id);
        this._settingsIds = [];
        this._widget?.destroy();
        this._widget = null;
        this._settings = null;
        super.destroy();
    }
});

export default class QuotaBarExtension extends Extension {
    enable() {
        this._indicator = new QuotaBarIndicator(this);
        Main.panel.addToStatusArea(this.uuid, this._indicator);
    }

    disable() {
        this._indicator?.destroy();
        this._indicator = null;
    }
}
