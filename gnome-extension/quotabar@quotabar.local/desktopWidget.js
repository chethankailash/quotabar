// QuotaBar desktop widget (UX-03).
//
// Wayland does not let ordinary windows pin themselves to the desktop, so the widget is a
// shell actor in global.window_group: above the wallpaper and any desktop-icons window (DING),
// below every normal window. Mutter restacks window actors on 'restacked'; we re-insert
// ourselves each time so we never end up above an application.
//
// Left-drag moves it (position is saved); right-click opens a small menu.

import GObject from 'gi://GObject';
import GLib from 'gi://GLib';
import St from 'gi://St';
import Clutter from 'gi://Clutter';
import Meta from 'gi://Meta';
import Cairo from 'cairo';

import * as Main from 'resource:///org/gnome/shell/ui/main.js';
import * as PopupMenu from 'resource:///org/gnome/shell/ui/popupMenu.js';

import {
    PROVIDERS, LEVEL_GRADIENTS, nowSeconds, formatDuration, formatPercent, level, capitalize,
    hexToRgb, deriveProvider, tightestWindow, logoIcon, label, guiMessage, formatClock, statusPill,
} from './common.js';

const EDGE_MARGIN = 40;

const RingGauge = GObject.registerClass(
class QuotaBarRingGauge extends St.DrawingArea {
    _init(styleClass) {
        super._init({style_class: `qbw-ring ${styleClass}`});
        this._fraction = 0;
        this._colors = PROVIDERS.claude.gradient;
        this._dimmed = false;
    }

    setValue(fraction, colors, dimmed) {
        this._fraction = Math.min(1, Math.max(0, fraction));
        this._colors = colors;
        this._dimmed = dimmed;
        this.queue_repaint();
    }

    vfunc_repaint() {
        const cr = this.get_context();
        const [w, h] = this.get_surface_size();
        const size = Math.min(w, h);
        const lineWidth = Math.max(4, Math.round(size * 0.085));
        const radius = size / 2 - lineWidth / 2 - 1;
        const cx = w / 2, cy = h / 2;
        const fg = this.get_theme_node().get_foreground_color();

        cr.setLineWidth(lineWidth);
        cr.setLineCap(Cairo.LineCap.ROUND);

        cr.arc(cx, cy, radius, 0, 2 * Math.PI);
        cr.setSourceRGBA(fg.red / 255, fg.green / 255, fg.blue / 255, 0.13);
        cr.stroke();

        if (this._fraction > 0) {
            const start = -Math.PI / 2;
            const end = start + 2 * Math.PI * Math.max(this._fraction, 0.004);
            const [a, b] = this._colors.map(hexToRgb);
            const alpha = this._dimmed ? 0.45 : 1;
            const g = new Cairo.LinearGradient(cx - radius, cy - radius, cx + radius, cy + radius);
            g.addColorStopRGBA(0, ...a, alpha);
            g.addColorStopRGBA(1, ...b, alpha);
            cr.arc(cx, cy, radius, start, end);
            cr.setSource(g);
            cr.stroke();
        }
        cr.$dispose();
    }
});

/** A ring with something (logo or percentage) centred inside it. */
function ringWithCenter(ringClass, center) {
    const stack = new St.Widget({layout_manager: new Clutter.BinLayout(), y_align: Clutter.ActorAlign.CENTER});
    const ring = new RingGauge(ringClass);
    stack.add_child(ring);
    center.x_align = Clutter.ActorAlign.CENTER;
    center.y_align = Clutter.ActorAlign.CENTER;
    stack.add_child(center);
    return {stack, ring};
}

function ringColors(w, p) {
    return LEVEL_GRADIENTS[level(w.remaining)] ?? PROVIDERS[p.provider].gradient;
}

function isDimmed(p, w) {
    return w.pending || ['unauthorized', 'error'].includes(p.state);
}

export const DesktopWidget = GObject.registerClass(
class QuotaBarDesktopWidget extends St.BoxLayout {
    _init({extensionPath, settings, onRefresh}) {
        super._init({
            style_class: 'qbw',
            orientation: Clutter.Orientation.VERTICAL,
            reactive: true,
            track_hover: true,
            accessible_name: 'QuotaBar desktop widget',
        });
        this._path = extensionPath;
        this._settings = settings;
        this._onRefresh = onRefresh;
        this._raw = [];
        this._tickers = [];
        this._grab = null;
        this._placed = false;
        this._laterId = 0;

        this._content = new St.BoxLayout({style_class: 'qbw-content'});
        this.add_child(this._content);

        global.window_group.add_child(this);
        this._restackId = global.display.connect('restacked', () => this._restack());
        this._monitorsId = Main.layoutManager.connect('monitors-changed', () => this._place());
        this._layoutId = this._settings.connect('changed::widget-layout', () => this._rebuild());
        this._restack();

        this._buildMenu();

        this._tickId = GLib.timeout_add_seconds(GLib.PRIORITY_DEFAULT, 1, () => {
            const now = nowSeconds();
            for (const t of this._tickers)
                t(now);
            return GLib.SOURCE_CONTINUE;
        });

        this._rebuild();
    }

    /** Called by the indicator with the latest raw provider list from the CLI. */
    update(rawProviders) {
        this._raw = rawProviders;
        this._rebuild();
    }

    // ---- stacking and placement ------------------------------------------------------

    _restack() {
        const group = global.window_group;
        if (this.get_parent() !== group)
            return;
        const desktopWindows = global.get_window_actors()
            .filter(a => a.meta_window?.get_window_type() === Meta.WindowType.DESKTOP);
        const below = desktopWindows.at(-1) ?? Main.layoutManager._backgroundGroup;
        if (below?.get_parent() === group)
            group.set_child_above_sibling(this, below);
        else
            group.set_child_below_sibling(this, null);
    }

    _workAreaFor(x, y) {
        const monitors = Main.layoutManager.monitors;
        let index = monitors.findIndex(m => x >= m.x && x < m.x + m.width && y >= m.y && y < m.y + m.height);
        if (index < 0)
            index = Main.layoutManager.primaryIndex;
        return Main.layoutManager.getWorkAreaForMonitor(index);
    }

    /** Position from settings, clamped onto a visible work area. Needs our size, so it runs
     *  before the next redraw rather than immediately. */
    _place() {
        if (this._grab || this._laterId)
            return;
        this._laterId = global.compositor.get_laters().add(Meta.LaterType.BEFORE_REDRAW, () => {
            this._laterId = 0;
            if (this._grab)
                return GLib.SOURCE_REMOVE;
            const [, natW] = this.get_preferred_width(-1);
            const [, natH] = this.get_preferred_height(natW);
            let x = this._settings.get_int('widget-x');
            let y = this._settings.get_int('widget-y');
            if (x < 0 || y < 0) {
                const wa = Main.layoutManager.getWorkAreaForMonitor(Main.layoutManager.primaryIndex);
                x = wa.x + wa.width - natW - EDGE_MARGIN;
                y = wa.y + EDGE_MARGIN;
            }
            this._moveClamped(x, y, natW, natH);
            this._placed = true;
            return GLib.SOURCE_REMOVE;
        });
    }

    _moveClamped(x, y, w = this.width, h = this.height) {
        const wa = this._workAreaFor(x + w / 2, y + h / 2);
        x = Math.round(Math.min(Math.max(x, wa.x), wa.x + Math.max(0, wa.width - w)));
        y = Math.round(Math.min(Math.max(y, wa.y), wa.y + Math.max(0, wa.height - h)));
        this.set_position(x, y);
        return [x, y];
    }

    // ---- input: drag to move, right-click for the menu ----------------------------------

    vfunc_button_press_event(event) {
        const button = event.get_button();
        if (button === Clutter.BUTTON_SECONDARY) {
            this._menu.toggle();
            return Clutter.EVENT_STOP;
        }
        if (button !== Clutter.BUTTON_PRIMARY)
            return Clutter.EVENT_PROPAGATE;
        const [x, y] = event.get_coords();
        this._dragOffset = [x - this.x, y - this.y];
        this._grab = global.stage.grab(this);
        this.add_style_pseudo_class('dragging');
        return Clutter.EVENT_STOP;
    }

    vfunc_motion_event(event) {
        if (!this._grab)
            return Clutter.EVENT_PROPAGATE;
        const [x, y] = event.get_coords();
        this.set_position(Math.round(x - this._dragOffset[0]), Math.round(y - this._dragOffset[1]));
        return Clutter.EVENT_STOP;
    }

    vfunc_button_release_event(event) {
        if (!this._grab || event.get_button() !== Clutter.BUTTON_PRIMARY)
            return Clutter.EVENT_PROPAGATE;
        this._endDrag(true);
        return Clutter.EVENT_STOP;
    }

    _endDrag(save) {
        this._grab?.dismiss();
        this._grab = null;
        this.remove_style_pseudo_class('dragging');
        if (save) {
            const [x, y] = this._moveClamped(this.x, this.y);
            this._settings.set_int('widget-x', x);
            this._settings.set_int('widget-y', y);
        }
    }

    _buildMenu() {
        this._menu = new PopupMenu.PopupMenu(this, 0.5, St.Side.TOP);
        this._menu.actor.add_style_class_name('qbw-menu');
        Main.uiGroup.add_child(this._menu.actor);
        this._menu.actor.hide();
        this._menuManager = new PopupMenu.PopupMenuManager(this);
        this._menuManager.addMenu(this._menu);

        this._compactItem = this._menu.addAction('Compact layout', () => this._settings.set_string('widget-layout', 'compact'));
        this._detailedItem = this._menu.addAction('Detailed layout', () => this._settings.set_string('widget-layout', 'detailed'));
        this._menu.addMenuItem(new PopupMenu.PopupSeparatorMenuItem());
        this._menu.addAction('Refresh now', () => this._onRefresh());
        this._menu.addAction('Reset position', () => {
            this._settings.set_int('widget-x', -1);
            this._settings.set_int('widget-y', -1);
            this._place();
        });
        this._menu.addAction('Hide desktop widget', () => this._settings.set_boolean('desktop-widget', false));
        this._menu.connect('open-state-changed', (_m, open) => {
            if (!open)
                return;
            const detailed = this._settings.get_string('widget-layout') === 'detailed';
            this._compactItem.setOrnament(detailed ? PopupMenu.Ornament.NONE : PopupMenu.Ornament.CHECK);
            this._detailedItem.setOrnament(detailed ? PopupMenu.Ornament.CHECK : PopupMenu.Ornament.NONE);
        });
    }

    // ---- content ----------------------------------------------------------------------

    _rebuild() {
        const detailed = this._settings.get_string('widget-layout') === 'detailed';
        this.style_class = `qbw ${detailed ? 'qbw-detailed' : 'qbw-compact'}`;
        this._content.destroy_all_children();
        this._content.orientation = detailed ? Clutter.Orientation.VERTICAL : Clutter.Orientation.HORIZONTAL;
        this._tickers = [];

        const now = nowSeconds();
        const providers = this._raw
            .filter(p => PROVIDERS[p.provider] && p.state !== 'not_installed')
            .map(p => deriveProvider(p, now));

        if (providers.length === 0) {
            this._content.add_child(label('QuotaBar · waiting for data', 'qbw-empty'));
        } else {
            for (const p of providers)
                this._content.add_child(detailed ? this._detailedBlock(p) : this._compactBlock(p));
        }
        this.accessible_name = `QuotaBar: ${providers.map(p => {
            const t = tightestWindow(p.windows);
            return `${PROVIDERS[p.provider].name} ${t ? `${formatPercent(t.remaining)} left` : 'unavailable'}`;
        }).join(', ')}`;

        // Move into place once on first build, and again after layout changes alter the size.
        this._place();
    }

    _statusDot(p) {
        const [text, kind] = statusPill(p);
        const dot = label(kind === 'live' ? 'Live' : text.replace('● ', ''), `qbw-status qbw-status-${kind}`);
        if (p.state === 'stale') {
            this._tickers.push(now => {
                dot.text = `Idle · ${formatDuration(now - p.observed_at)}`;
            });
        }
        return dot;
    }

    /** Compact: ring with the logo inside, big number for the tightest window, countdown. */
    _compactBlock(p) {
        const block = new St.BoxLayout({style_class: 'qbw-block'});
        const tight = tightestWindow(p.windows);

        const {stack, ring} = ringWithCenter('qbw-ring-compact', logoIcon(this._path, p.provider, 'qbw-ring-logo'));
        if (tight)
            ring.setValue(tight.remaining / 100, ringColors(tight, p), isDimmed(p, tight));
        block.add_child(stack);

        const text = new St.BoxLayout({orientation: Clutter.Orientation.VERTICAL, style_class: 'qbw-text', y_align: Clutter.ActorAlign.CENTER});
        const nameRow = new St.BoxLayout({style_class: 'qbw-name-row'});
        nameRow.add_child(label(PROVIDERS[p.provider].name, 'qbw-name'));
        nameRow.add_child(this._statusDot(p));
        text.add_child(nameRow);

        if (tight) {
            const pctRow = new St.BoxLayout({style_class: 'qbw-pct-row'});
            const pct = label(formatPercent(tight.remaining), 'qbw-pct', {y_align: Clutter.ActorAlign.END});
            const lvl = level(tight.remaining);
            if (lvl !== 'ok')
                pct.add_style_class_name(`qbw-level-${lvl}`);
            pctRow.add_child(pct);
            pctRow.add_child(label(`left · ${tight.short_label ?? tight.label}`, 'qbw-unit', {y_align: Clutter.ActorAlign.END}));
            text.add_child(pctRow);

            const reset = label('', 'qbw-reset');
            const update = now => {
                if (tight.resets_at == null)
                    reset.text = 'Reset time unavailable';
                else if (tight.resets_at <= now)
                    reset.text = 'Reset pending';
                else
                    reset.text = `Resets in ${formatDuration(tight.resets_at - now)}`;
            };
            update(nowSeconds());
            this._tickers.push(update);
            text.add_child(reset);

            const others = p.windows.filter(w => w !== tight)
                .map(w => `${w.short_label ?? w.label} ${formatPercent(w.remaining)}`);
            if (others.length)
                text.add_child(label(others.join('  ·  '), 'qbw-others'));
        } else {
            text.add_child(label(guiMessage(p) ?? 'No data', 'qbw-reset'));
        }
        block.add_child(text);
        return block;
    }

    /** Detailed: header per provider, then one ring per window with reset information. */
    _detailedBlock(p) {
        const meta = PROVIDERS[p.provider];
        const section = new St.BoxLayout({orientation: Clutter.Orientation.VERTICAL, style_class: `qbw-section qbw-section-${p.provider}`});

        const head = new St.BoxLayout({style_class: 'qbw-head'});
        head.add_child(logoIcon(this._path, p.provider, 'qbw-head-logo'));
        head.add_child(label(meta.name, 'qbw-name'));
        if (p.plan)
            head.add_child(label(capitalize(p.plan), 'qbw-plan'));
        head.add_child(new St.Widget({x_expand: true}));
        head.add_child(this._statusDot(p));
        section.add_child(head);

        if (p.windows.length === 0) {
            section.add_child(label(guiMessage(p) ?? 'No data', 'qbw-reset'));
            return section;
        }

        const rings = new St.BoxLayout({style_class: 'qbw-rings'});
        for (const w of p.windows) {
            const col = new St.BoxLayout({orientation: Clutter.Orientation.VERTICAL, style_class: 'qbw-ring-col', x_expand: true});
            const center = new St.BoxLayout({orientation: Clutter.Orientation.VERTICAL});
            const pct = label(formatPercent(w.remaining), 'qbw-ring-pct', {x_align: Clutter.ActorAlign.CENTER});
            const lvl = level(w.remaining);
            if (lvl !== 'ok')
                pct.add_style_class_name(`qbw-level-${lvl}`);
            center.add_child(pct);
            center.add_child(label('left', 'qbw-ring-sub', {x_align: Clutter.ActorAlign.CENTER}));
            const {stack, ring} = ringWithCenter('qbw-ring-detailed', center);
            stack.x_align = Clutter.ActorAlign.CENTER;
            ring.setValue(w.remaining / 100, ringColors(w, p), isDimmed(p, w));
            col.add_child(stack);
            col.add_child(label(w.label, 'qbw-window-label', {x_align: Clutter.ActorAlign.CENTER}));

            const when = label('', 'qbw-when', {x_align: Clutter.ActorAlign.CENTER});
            const at = label('', 'qbw-at', {x_align: Clutter.ActorAlign.CENTER});
            const update = now => {
                if (w.resets_at == null) {
                    when.text = 'reset unknown';
                    at.text = '';
                } else if (w.resets_at <= now) {
                    when.text = 'reset pending';
                    at.text = '';
                } else {
                    when.text = `in ${formatDuration(w.resets_at - now)}`;
                    at.text = formatClock(w.resets_at, now);
                }
            };
            update(nowSeconds());
            this._tickers.push(update);
            col.add_child(when);
            col.add_child(at);
            rings.add_child(col);
        }
        section.add_child(rings);

        const message = guiMessage(p);
        if (message) {
            const m = label(message, 'qbw-message');
            m.clutter_text.line_wrap = true;
            section.add_child(m);
        }
        return section;
    }

    destroy() {
        if (this._grab)
            this._endDrag(false);
        if (this._tickId)
            GLib.source_remove(this._tickId);
        this._tickId = 0;
        if (this._laterId)
            global.compositor.get_laters().remove(this._laterId);
        this._laterId = 0;
        global.display.disconnect(this._restackId);
        Main.layoutManager.disconnect(this._monitorsId);
        this._settings.disconnect(this._layoutId);
        this._menu?.destroy();
        this._menu = null;
        this._menuManager = null;
        this._tickers = [];
        super.destroy();
    }
});
