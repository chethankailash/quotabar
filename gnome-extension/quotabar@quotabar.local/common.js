// Shared helpers and widgets for the QuotaBar panel menu and desktop widget.

import GObject from 'gi://GObject';
import GLib from 'gi://GLib';
import Gio from 'gi://Gio';
import St from 'gi://St';
import Clutter from 'gi://Clutter';
import Pango from 'gi://Pango';
import Cairo from 'cairo';

export const STALE_AFTER_SECONDS = 300;

export const PROVIDERS = {
    claude: {
        name: 'Claude',
        icon: 'claude.svg',
        via: 'via Claude Code',
        gradient: ['#F0A285', '#D97757'],
        usageUrl: 'https://claude.ai/settings/usage',
        idleHint: 'Updates while you use Claude Code.',
    },
    codex: {
        name: 'Codex',
        icon: 'codex.png',
        via: 'via Codex',
        gradient: ['#ABA1FF', '#4F5BFF'],
        usageUrl: 'https://chatgpt.com/codex/settings/usage',
        idleHint: null,
    },
};
export const ORDER = ['claude', 'codex'];

export const LEVEL_GRADIENTS = {
    warn: ['#FFD27A', '#F5A524'],
    crit: ['#FF8A80', '#E5484D'],
};

// ---------------------------------------------------------------------------------------
// Pure helpers

export function nowSeconds() {
    return Math.floor(GLib.get_real_time() / 1_000_000);
}

export function formatDuration(secs) {
    secs = Math.max(0, Math.floor(secs));
    const d = Math.floor(secs / 86400);
    const h = Math.floor((secs % 86400) / 3600);
    const m = Math.floor((secs % 3600) / 60);
    if (d > 0)
        return `${d}d ${h}h`;
    if (h > 0)
        return `${h}h ${m}m`;
    if (m > 0)
        return `${m}m`;
    return `${secs}s`;
}

export function formatPercent(p) {
    if (p > 0 && p < 1)
        return '<1%';
    return `${Math.floor(p)}%`;
}

export function level(remaining) {
    if (remaining < 10)
        return 'crit';
    if (remaining < 20)
        return 'warn';
    return 'ok';
}

export function capitalize(s) {
    return s ? s.charAt(0).toUpperCase() + s.slice(1) : s;
}

export function hexToRgb(hex) {
    const n = parseInt(hex.slice(1), 16);
    return [((n >> 16) & 255) / 255, ((n >> 8) & 255) / 255, (n & 255) / 255];
}

/** Recompute everything time-dependent from the raw report, so the view stays honest
 *  between CLI runs: staleness, remaining time and pending resets. */
export function deriveProvider(p, now) {
    let state = p.state;
    const age = p.observed_at ? Math.max(0, now - p.observed_at) : null;
    if (state === 'fresh' && age !== null && age > STALE_AFTER_SECONDS)
        state = 'stale';
    const windows = (p.windows ?? []).map(w => {
        const remaining = Math.min(100, Math.max(0, 100 - w.used_percent));
        const pending = w.resets_at != null && w.resets_at <= now &&
            p.observed_at != null && w.resets_at > p.observed_at;
        return {
            ...w,
            remaining,
            pending,
            resetsIn: w.resets_at != null ? Math.max(0, w.resets_at - now) : null,
        };
    });
    return {...p, state, age, windows};
}

/** The binding constraint: the window with the least allowance left. */
export function tightestWindow(windows) {
    let best = null;
    for (const w of windows) {
        if (!best || w.remaining < best.remaining)
            best = w;
    }
    return best;
}

// ---------------------------------------------------------------------------------------
// Widgets

export const GradientBar = GObject.registerClass(
class QuotaBarGradientBar extends St.DrawingArea {
    _init() {
        super._init({style_class: 'qb-bar', x_expand: true});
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
        const r = h / 2;
        const fg = this.get_theme_node().get_foreground_color();

        const roundedRect = (x, width) => {
            const rad = Math.min(r, width / 2);
            cr.newSubPath();
            cr.arc(x + width - rad, rad, rad, -Math.PI / 2, Math.PI / 2);
            cr.arc(x + rad, h - rad, rad, Math.PI / 2, 3 * Math.PI / 2);
            cr.closePath();
        };

        // Track, tinted from the theme's foreground so it works in light and dark.
        roundedRect(0, w);
        cr.setSourceRGBA(fg.red / 255, fg.green / 255, fg.blue / 255, 0.12);
        cr.fill();

        if (this._fraction > 0) {
            const fw = Math.max(h, w * this._fraction);
            const [a, b] = this._colors.map(hexToRgb);
            const alpha = this._dimmed ? 0.45 : 1;
            const g = new Cairo.LinearGradient(0, 0, fw, 0);
            g.addColorStopRGBA(0, ...a, alpha);
            g.addColorStopRGBA(1, ...b, alpha);
            roundedRect(0, fw);
            cr.setSource(g);
            cr.fill();

            // Soft highlight along the top half for a little depth.
            const shine = new Cairo.LinearGradient(0, 0, 0, h);
            shine.addColorStopRGBA(0, 1, 1, 1, 0.28 * alpha);
            shine.addColorStopRGBA(0.6, 1, 1, 1, 0);
            roundedRect(0, fw);
            cr.setSource(shine);
            cr.fill();
        }
        cr.$dispose();
    }
});

// Icon sizes come from the stylesheet (in em) so they follow text scaling (NF-04).
export function logoIcon(extensionPath, providerId, styleClass) {
    const file = Gio.File.new_for_path(
        GLib.build_filenamev([extensionPath, 'icons', PROVIDERS[providerId].icon]));
    return new St.Icon({
        gicon: new Gio.FileIcon({file}),
        style_class: styleClass,
        y_align: Clutter.ActorAlign.CENTER,
    });
}

export function label(text, styleClass, props = {}) {
    return new St.Label({text, style_class: styleClass, y_align: Clutter.ActorAlign.CENTER, ...props});
}

export function wrappingLabel(text, styleClass) {
    const l = label(text, styleClass, {x_expand: true});
    l.clutter_text.line_wrap = true;
    l.clutter_text.line_wrap_mode = Pango.WrapMode.WORD_CHAR;
    l.clutter_text.ellipsize = Pango.EllipsizeMode.NONE;
    return l;
}

/** The CLI's messages are written for a terminal; the panel uses its own wording. */
export function guiMessage(p) {
    const name = PROVIDERS[p.provider].name;
    switch (p.state) {
    case 'unauthorized':
        return p.provider === 'codex'
            ? 'Signed out of Codex. Run `codex login` in a terminal, then refresh.'
            : `Signed out of ${name}.`;
    case 'waiting':
        return p.provider === 'claude'
            ? 'No data yet. Run `quotabar setup claude`, then send a message in Claude Code.'
            : 'Waiting for the first reading.';
    case 'unsupported':
        return `${name} does not report usage limits for this account.`;
    case 'error':
        return p.windows?.length
            ? `Could not refresh ${name}; showing the last known values.`
            : `Could not read ${name} usage.`;
    default:
        return p.message ?? null; // e.g. "Provider reports included usage is currently blocked."
    }
}

// ---------------------------------------------------------------------------------------
// Clock formatting

let interfaceSettings = null;

export function clockFormat() {
    try {
        interfaceSettings ??= new Gio.Settings({schema_id: 'org.gnome.desktop.interface'});
        return interfaceSettings.get_string('clock-format');
    } catch {
        return '24h';
    }
}

export function releaseClockSettings() {
    interfaceSettings = null;
}

/** "14:50" today, "Fri 11 Dec, 14:00" on other days; follows the 12h/24h setting. */
export function formatClock(ts, now) {
    const t = GLib.DateTime.new_from_unix_local(ts);
    const today = GLib.DateTime.new_from_unix_local(now);
    const time = t.format(clockFormat() === '12h' ? '%l:%M %p' : '%H:%M').trim();
    const sameDay = t.get_year() === today.get_year() && t.get_day_of_year() === today.get_day_of_year();
    return sameDay ? time : `${t.format('%a %e %b').replace(/\s+/g, ' ')}, ${time}`;
}

/** Status pill text and style for a derived provider. */
export function statusPill(p) {
    const map = {
        fresh: ['● Live', 'live'],
        stale: [`Idle · ${formatDuration(p.age ?? 0)}`, 'idle'],
        waiting: ['Waiting', 'idle'],
        unauthorized: ['Signed out', 'bad'],
        error: ['Error', 'bad'],
        unsupported: ['Unavailable', 'idle'],
    };
    return map[p.state] ?? [p.state, 'idle'];
}
