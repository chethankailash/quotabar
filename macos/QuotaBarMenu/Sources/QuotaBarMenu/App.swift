import AppKit
import QuotaBarCore
import SwiftUI

/// Menu bar item (AppKit, so the label can mix logos and text and follow the menu bar's
/// light/dark appearance) with a SwiftUI popover.
@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate, NSPopoverDelegate {
    private let model = Model()
    private let widgetSettings = WidgetSettings()
    private var widget: DesktopWidgetController?
    private var statusItem: NSStatusItem!
    private let popover = NSPopover()

    func applicationDidFinishLaunching(_ notification: Notification) {
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        if let button = statusItem.button {
            button.target = self
            button.action = #selector(togglePopover(_:))
            button.imagePosition = .noImage
        }
        popover.behavior = .transient
        popover.animates = true
        popover.delegate = self
        popover.contentViewController = NSHostingController(
            rootView: PopoverView(
                model: model, widgetSettings: widgetSettings, quit: { NSApp.terminate(nil) }))

        model.onChange = { [weak self] in self?.renderLabel() }
        renderLabel()
        model.start()
        widget = DesktopWidgetController(model: model, settings: widgetSettings)
    }

    @objc private func togglePopover(_ sender: NSStatusBarButton) {
        if popover.isShown {
            popover.performClose(sender)
        } else {
            model.popoverOpened()
            popover.show(relativeTo: sender.bounds, of: sender, preferredEdge: .minY)
            popover.contentViewController?.view.window?.makeKey()
            NSApp.activate(ignoringOtherApps: true)
        }
    }

    func popoverDidClose(_ notification: Notification) {
        model.popoverClosed()
    }

    /// "[logo] 75%  [logo] 43%", colored by level and muted when not current.
    private func renderLabel() {
        guard let button = statusItem?.button else { return }
        let providers = model.providers
        let font = NSFont.monospacedDigitSystemFont(ofSize: NSFont.systemFontSize, weight: .medium)
        let title = NSMutableAttributedString()
        var spoken: [String] = []

        for p in providers {
            guard let info = p.info else { continue }
            if title.length > 0 {
                title.append(NSAttributedString(string: "  ", attributes: [.font: font]))
            }
            let tight = p.tightest
            let quiet = isQuiet(p)
            if let logo = Logos.image(info.icon) {
                let attachment = NSTextAttachment()
                attachment.image = logo
                attachment.bounds = CGRect(x: 0, y: -3, width: 15, height: 15)
                let a = NSMutableAttributedString(attachment: attachment)
                if quiet {
                    a.addAttribute(.foregroundColor, value: NSColor.labelColor.withAlphaComponent(0.5),
                                   range: NSRange(location: 0, length: a.length))
                }
                title.append(a)
                title.append(NSAttributedString(string: " ", attributes: [.font: font]))
            } else {
                title.append(NSAttributedString(string: "\(info.name) ", attributes: [.font: font]))
            }
            let text: String
            var color = NSColor.labelColor
            if let tight {
                text = formatPercent(tight.remaining)
                switch Level(remaining: tight.remaining) {
                case .ok: break
                case .warn: color = .systemOrange
                case .crit: color = .systemRed
                }
                spoken.append("\(info.name) \(text) left")
            } else {
                text = p.state == "unauthorized" ? "!" : "–"
                spoken.append("\(info.name) unavailable")
            }
            if quiet { color = color.withAlphaComponent(0.5) }
            title.append(NSAttributedString(string: text, attributes: [.font: font, .foregroundColor: color]))
        }
        if title.length == 0 {
            title.append(NSAttributedString(
                string: model.error == nil ? "QuotaBar" : "QuotaBar !", attributes: [.font: font]))
        }
        button.attributedTitle = title
        button.setAccessibilityLabel(spoken.isEmpty ? "QuotaBar" : "QuotaBar: " + spoken.joined(separator: ", "))
    }
}

@main
enum QuotaBarMenuApp {
    @MainActor
    static func main() {
        let app = NSApplication.shared
        app.setActivationPolicy(.accessory)  // menu bar only, no Dock icon
        let delegate = AppDelegate()  // app.delegate is weak; this frame outlives run()
        app.delegate = delegate
        app.run()
    }
}
