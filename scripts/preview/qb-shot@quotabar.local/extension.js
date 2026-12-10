// Dev-only helper, loaded only by scripts/preview-extension.sh in a headless shell.
import GLib from 'gi://GLib';
import Gio from 'gi://Gio';
import Shell from 'gi://Shell';
import Clutter from 'gi://Clutter';
import {Extension} from 'resource:///org/gnome/shell/extensions/extension.js';
import * as Main from 'resource:///org/gnome/shell/ui/main.js';

Gio._promisify(Shell.Screenshot.prototype, 'screenshot_area');

const sleep = ms => new Promise(r => GLib.timeout_add(GLib.PRIORITY_DEFAULT, ms, () => { r(); return GLib.SOURCE_REMOVE; }));

async function shoot(path, x, y, w, h) {
    const stream = Gio.File.new_for_path(path).replace(null, false, Gio.FileCreateFlags.NONE, null);
    await new Shell.Screenshot().screenshot_area(x, y, w, h, stream);
    stream.close(null);
}

export default class QbShot extends Extension {
    enable() {
        const out = GLib.getenv('QB_SHOT_OUT');
        const scheme = GLib.getenv('QB_SHOT_SCHEME') ?? 'prefer-dark';
        const iface = new Gio.Settings({schema_id: 'org.gnome.desktop.interface'});
        iface.set_string('color-scheme', scheme);
        const textScale = parseFloat(GLib.getenv('QB_SHOT_TEXT_SCALE') ?? '1');
        if (textScale !== 1)
            iface.set_double('text-scaling-factor', textScale);
        this._run(out).catch(e => {
            GLib.file_set_contents(`${out}/error.txt`, `${e}\n${e.stack}`);
        });
    }

    async _run(out) {
        await sleep(4000);
        Main.overview.hide();
        await sleep(6000); // let QuotaBar fetch (Codex app-server takes ~1 s)
        const indicator = Main.panel.statusArea['quotabar@quotabar.local'];
        if (!indicator)
            throw new Error('QuotaBar indicator not found in panel');
        const [px, py] = indicator.get_transformed_position();
        const [pw, ph] = indicator.get_transformed_size();
        await shoot(`${out}/panel.png`, Math.max(0, px - 40), 0, pw + 80, ph);
        indicator.menu.open(false);
        await sleep(1500);
        const box = indicator.menu.actor;
        const [mx, my] = box.get_transformed_position();
        const [mw, mh] = box.get_transformed_size();
        await shoot(`${out}/menu.png`, Math.max(0, mx - 16), 0, mw + 32, my + mh + 16);
        indicator.menu.close(false);

        // Desktop widget: compact, then detailed.
        const settings = Main.extensionManager.lookup('quotabar@quotabar.local').stateObj.getSettings();
        settings.set_string('widget-layout', 'compact');
        settings.set_boolean('desktop-widget', true);
        await sleep(1500);
        const widget = indicator._widget;
        if (!widget)
            throw new Error('desktop widget not created');
        const crop = async name => {
            const [wx, wy] = widget.get_transformed_position();
            const [ww, wh] = widget.get_transformed_size();
            await shoot(`${out}/${name}.png`, Math.max(0, wx - 30), Math.max(0, wy - 30), ww + 60, wh + 60);
        };
        await crop('widget-compact');

        if (GLib.getenv('QB_SHOT_DRAG') === '1') {
            const seat = Clutter.get_default_backend().get_default_seat();
            const ptr = seat.create_virtual_device(Clutter.InputDeviceType.POINTER_DEVICE);
            const t = () => GLib.get_monotonic_time();
            const [x0, y0] = widget.get_transformed_position();
            const [ww, wh] = widget.get_transformed_size();
            const sx = x0 + ww / 2, sy = y0 + wh / 2;
            ptr.notify_absolute_motion(t(), sx, sy);
            await sleep(200);
            ptr.notify_button(t(), Clutter.BUTTON_PRIMARY, Clutter.ButtonState.PRESSED);
            for (let i = 1; i <= 10; i++) {
                await sleep(30);
                ptr.notify_absolute_motion(t(), sx - 60 * i, sy + 40 * i);
            }
            ptr.notify_button(t(), Clutter.BUTTON_PRIMARY, Clutter.ButtonState.RELEASED);
            await sleep(500);
            const [x1, y1] = widget.get_transformed_position();
            // Drag far off-screen: must be clamped back into the work area.
            ptr.notify_absolute_motion(t(), x1 + 20, y1 + 20);
            await sleep(100);
            ptr.notify_button(t(), Clutter.BUTTON_PRIMARY, Clutter.ButtonState.PRESSED);
            for (let i = 1; i <= 10; i++) {
                await sleep(30);
                ptr.notify_absolute_motion(t(), x1 + 20 + 300 * i, y1 + 20 + 200 * i);
            }
            ptr.notify_button(t(), Clutter.BUTTON_PRIMARY, Clutter.ButtonState.RELEASED);
            await sleep(500);
            const [x2, y2] = widget.get_transformed_position();
            const wa = Main.layoutManager.getWorkAreaForMonitor(Main.layoutManager.primaryIndex);
            // Right-click opens the widget menu.
            ptr.notify_absolute_motion(t(), x2 + 30, y2 + 30);
            await sleep(100);
            ptr.notify_button(t(), Clutter.BUTTON_SECONDARY, Clutter.ButtonState.PRESSED);
            ptr.notify_button(t(), Clutter.BUTTON_SECONDARY, Clutter.ButtonState.RELEASED);
            await sleep(800);
            const menuOpen = widget._menu?.isOpen ?? false;
            await shoot(`${out}/widget-menu.png`, 0, 0, global.stage.width, global.stage.height);
            widget._menu?.close(false);
            GLib.file_set_contents(`${out}/drag.txt`, [
                `start ${Math.round(x0)},${Math.round(y0)} -> after drag ${Math.round(x1)},${Math.round(y1)} (expected about ${Math.round(x0 - 600)},${Math.round(y0 + 400)})`,
                `saved settings ${settings.get_int('widget-x')},${settings.get_int('widget-y')}`,
                `after off-screen drag ${Math.round(x2)},${Math.round(y2)}; work area ${wa.x},${wa.y} ${wa.width}x${wa.height}; size ${Math.round(ww)}x${Math.round(wh)}`,
                `inside work area: ${x2 >= wa.x && y2 >= wa.y && x2 + ww <= wa.x + wa.width && y2 + wh <= wa.y + wa.height}`,
                `right-click menu open: ${menuOpen}`,
            ].join('\n') + '\n');
            settings.set_int('widget-x', -1);
            settings.set_int('widget-y', -1);
            widget._place();
            await sleep(500);
        }
        const [sw, sh] = [global.stage.width, global.stage.height];
        await shoot(`${out}/desktop.png`, 0, 0, sw, sh);
        settings.set_string('widget-layout', 'detailed');
        await sleep(1500);
        await crop('widget-detailed');
        if (GLib.getenv('QB_SHOT_DEBUG') === '1') {
            const lines = [];
            const walk = (actor, depth) => {
                const box = actor.get_allocation_box();
                const [, , natW] = [0, ...actor.get_preferred_width(-1)];
                lines.push(`${'  '.repeat(depth)}${actor.constructor.name} .${actor.style_class ?? ''} ` +
                    `${Math.round(box.get_width())}x${Math.round(box.get_height())} ` +
                    `pref-h=${actor.get_preferred_height(box.get_width()).map(Math.round)}` +
                    (actor.text !== undefined ? ` "${actor.text}"` : ''));
                for (const c of actor.get_children())
                    walk(c, depth + 1);
            };
            walk(widget, 0);
            GLib.file_set_contents(`${out}/tree.txt`, lines.join('\n'));
        }

        // Stacking: an application window must cover the widget.
        if (GLib.getenv('QB_SHOT_STACKING') === '1') {
            const [wx, wy] = widget.get_transformed_position();
            GLib.spawn_command_line_async('gnome-calculator');
            await sleep(5000);
            const win = global.get_window_actors().map(a => a.meta_window)
                .find(w => w.get_window_type() === 0 /* NORMAL */);
            if (win) {
                win.move_frame(true, Math.max(0, wx - 40), Math.max(40, wy - 20));
                await sleep(1000);
            }
            await shoot(`${out}/stacking.png`, 0, 0, sw, sh);
            const group = global.window_group;
            const kids = group.get_children();
            const wIdx = kids.indexOf(widget);
            const aIdx = win ? kids.indexOf(win.get_compositor_private()) : -1;
            GLib.file_set_contents(`${out}/stacking.txt`,
                `window found: ${!!win}\nwidget index ${wIdx}, app window index ${aIdx}\nwidget below app: ${win ? wIdx < aIdx : 'n/a'}\n`);
        }
        GLib.file_set_contents(`${out}/done`, 'ok');
    }

    disable() {}
}
