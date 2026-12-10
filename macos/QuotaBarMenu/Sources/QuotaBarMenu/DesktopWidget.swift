import AppKit
import Combine
import QuotaBarCore
import SwiftUI

// Desktop widget: the macOS counterpart of gnome-extension/.../desktopWidget.js.
// A borderless panel just above the desktop icons and below every app window, on all
// Spaces. Drag with the left button (position saved, kept on screen); right-click for
// layout, refresh, reset position and hide.

/// Widget preferences, kept in UserDefaults.
@MainActor
final class WidgetSettings: ObservableObject {
    private let defaults = UserDefaults.standard
    private enum Key {
        static let enabled = "desktopWidget"
        static let layout = "widgetLayout"
        static let x = "widgetLeft"
        static let y = "widgetTop"
    }

    @Published var enabled: Bool {
        didSet { defaults.set(enabled, forKey: Key.enabled) }
    }
    @Published var detailed: Bool {
        didSet { defaults.set(detailed ? "detailed" : "compact", forKey: Key.layout) }
    }

    init() {
        enabled = defaults.bool(forKey: Key.enabled)
        detailed = defaults.string(forKey: Key.layout) == "detailed"
    }

    /// Saved top-left corner in screen coordinates, or nil for the default spot.
    var topLeft: CGPoint? {
        get {
            guard defaults.object(forKey: Key.x) != nil, defaults.object(forKey: Key.y) != nil else {
                return nil
            }
            return CGPoint(x: defaults.double(forKey: Key.x), y: defaults.double(forKey: Key.y))
        }
        set {
            if let p = newValue {
                defaults.set(Double(p.x), forKey: Key.x)
                defaults.set(Double(p.y), forKey: Key.y)
            } else {
                defaults.removeObject(forKey: Key.x)
                defaults.removeObject(forKey: Key.y)
            }
        }
    }
}

@MainActor
final class DesktopWidgetController {
    private static let edgeMargin: CGFloat = 40

    private let model: Model
    private let settings: WidgetSettings
    private var panel: NSPanel?
    private var placing = false
    private var subscriptions = Set<AnyCancellable>()
    private var observers: [NSObjectProtocol] = []

    init(model: Model, settings: WidgetSettings) {
        self.model = model
        self.settings = settings
        // @Published emits before the property changes, so use the emitted value.
        settings.$enabled.removeDuplicates().sink { [weak self] on in
            Task { @MainActor in
                if on { self?.show() } else { self?.hide() }
            }
        }.store(in: &subscriptions)
        settings.$detailed.removeDuplicates().dropFirst().sink { [weak self] _ in
            // Let SwiftUI lay out the new size, then keep the corner in place.
            Task { @MainActor in self?.place() }
        }.store(in: &subscriptions)
        observers.append(NotificationCenter.default.addObserver(
            forName: NSApplication.didChangeScreenParametersNotification, object: nil, queue: .main
        ) { [weak self] _ in
            Task { @MainActor in self?.place() }
        })
    }

    private func show() {
        guard panel == nil else { return }
        let panel = NSPanel(
            contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered, defer: false)
        // Above the Finder desktop icons (so clicks reach us), below normal windows.
        panel.level = NSWindow.Level(rawValue: Int(CGWindowLevelForKey(.desktopIconWindow)) + 1)
        panel.collectionBehavior = [.canJoinAllSpaces, .stationary, .ignoresCycle, .fullScreenNone]
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = true
        panel.hidesOnDeactivate = false
        panel.isReleasedWhenClosed = false
        panel.isMovable = true
        panel.setAccessibilityLabel("QuotaBar desktop widget")

        let host = WidgetHostingView(rootView: DesktopWidgetView(model: model, settings: settings))
        host.onRightClick = { [weak self] event, view in self?.showMenu(event, in: view) }
        panel.contentView = host
        panel.setContentSize(host.fittingSize)

        observers.append(NotificationCenter.default.addObserver(
            forName: NSWindow.didMoveNotification, object: panel, queue: .main
        ) { [weak self] _ in
            Task { @MainActor in self?.userMoved() }
        })
        observers.append(NotificationCenter.default.addObserver(
            forName: NSWindow.didResizeNotification, object: panel, queue: .main
        ) { [weak self] _ in
            Task { @MainActor in self?.place() }
        })

        self.panel = panel
        place()
        panel.orderFront(nil)
        model.startTicking("widget")
    }

    private func hide() {
        guard let panel else { return }
        model.stopTicking("widget")
        panel.orderOut(nil)
        // Keep only the screen-change observer (the first one).
        for o in observers.dropFirst() { NotificationCenter.default.removeObserver(o) }
        observers = Array(observers.prefix(1))
        self.panel = nil
    }

    /// Put the panel at its saved corner (or the default), clamped to the visible frame.
    private func place() {
        guard let panel else { return }
        let size = panel.frame.size
        let saved = settings.topLeft
        let screen = saved.flatMap { p in NSScreen.screens.first { $0.frame.contains(p) } }
            ?? NSScreen.main ?? NSScreen.screens.first
        guard let vf = screen?.visibleFrame else { return }
        let wanted = saved ?? CGPoint(
            x: vf.maxX - size.width - Self.edgeMargin, y: vf.maxY - Self.edgeMargin)
        let clamped = Self.clamp(wanted, size: size, in: vf)
        placing = true
        panel.setFrameTopLeftPoint(clamped)
        placing = false
    }

    private func userMoved() {
        guard !placing, let panel else { return }
        let vf = (panel.screen ?? NSScreen.main)?.visibleFrame ?? panel.frame
        let topLeft = CGPoint(x: panel.frame.minX, y: panel.frame.maxY)
        let clamped = Self.clamp(topLeft, size: panel.frame.size, in: vf)
        settings.topLeft = clamped
        if clamped != topLeft {
            placing = true
            panel.setFrameTopLeftPoint(clamped)
            placing = false
        }
    }

    static func clamp(_ topLeft: CGPoint, size: CGSize, in vf: CGRect) -> CGPoint {
        CGPoint(
            x: min(max(topLeft.x, vf.minX), max(vf.minX, vf.maxX - size.width)),
            y: max(min(topLeft.y, vf.maxY), min(vf.maxY, vf.minY + size.height)))
    }

    private func showMenu(_ event: NSEvent, in view: NSView) {
        let menu = NSMenu()
        menu.addItem(ClosureMenuItem("Compact layout", checked: !settings.detailed) { [weak self] in
            self?.settings.detailed = false
        })
        menu.addItem(ClosureMenuItem("Detailed layout", checked: settings.detailed) { [weak self] in
            self?.settings.detailed = true
        })
        menu.addItem(.separator())
        menu.addItem(ClosureMenuItem("Refresh now") { [weak self] in
            self?.model.fetch(refresh: true)
        })
        menu.addItem(ClosureMenuItem("Reset position") { [weak self] in
            self?.settings.topLeft = nil
            self?.place()
        })
        menu.addItem(ClosureMenuItem("Hide desktop widget") { [weak self] in
            self?.settings.enabled = false
        })
        NSMenu.popUpContextMenu(menu, with: event, for: view)
    }
}

/// Hosting view that drags its window with the left button and reports right-clicks.
final class WidgetHostingView<Content: View>: NSHostingView<Content> {
    var onRightClick: ((NSEvent, NSView) -> Void)?

    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    override func mouseDown(with event: NSEvent) {
        window?.performDrag(with: event)
    }

    override func rightMouseDown(with event: NSEvent) {
        onRightClick?(event, self)
    }
}

final class ClosureMenuItem: NSMenuItem {
    private let handler: () -> Void

    init(_ title: String, checked: Bool = false, handler: @escaping () -> Void) {
        self.handler = handler
        super.init(title: title, action: #selector(fire), keyEquivalent: "")
        target = self
        state = checked ? .on : .off
    }

    @available(*, unavailable)
    required init(coder: NSCoder) { fatalError("not used") }

    @objc private func fire() { handler() }
}

// MARK: Views

struct DesktopWidgetView: View {
    @ObservedObject var model: Model
    @ObservedObject var settings: WidgetSettings

    var body: some View {
        let providers = model.providers
        Group {
            if providers.isEmpty {
                Text(model.error ?? "QuotaBar · waiting for data")
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .padding(.vertical, 6)
            } else if settings.detailed {
                VStack(spacing: 12) {
                    ForEach(providers) { DetailedBlock(provider: $0, now: model.now) }
                }
                .frame(width: 340)
            } else {
                HStack(alignment: .top, spacing: 22) {
                    ForEach(providers) { CompactBlock(provider: $0, now: model.now) }
                }
            }
        }
        .padding(16)
        .background(
            RoundedRectangle(cornerRadius: 22, style: .continuous)
                .fill(.ultraThinMaterial))
        .overlay(
            RoundedRectangle(cornerRadius: 22, style: .continuous)
                .strokeBorder(Color.white.opacity(0.1), lineWidth: 1))
        .environment(\.colorScheme, .dark)
        .fixedSize()
    }
}

struct Ring<Center: View>: View {
    let fraction: Double
    let colors: (String, String)
    let dimmed: Bool
    let size: CGFloat
    let lineWidth: CGFloat
    @ViewBuilder let center: () -> Center

    var body: some View {
        let f = max(0, min(1, fraction))
        ZStack {
            Circle().stroke(Color.white.opacity(0.12), lineWidth: lineWidth)
            Circle()
                .trim(from: 0, to: f)
                .stroke(
                    AngularGradient(
                        colors: [Color(hex: colors.0), Color(hex: colors.1)],
                        center: .center, startAngle: .degrees(0), endAngle: .degrees(360 * max(f, 0.01))),
                    style: StrokeStyle(lineWidth: lineWidth, lineCap: .round))
                .rotationEffect(.degrees(-90))
                .opacity(dimmed ? 0.45 : 1)
            center()
        }
        .frame(width: size, height: size)
        .padding(lineWidth / 2)
    }
}

/// Compact: ring with the logo inside, big number for the tightest window, countdown.
struct CompactBlock: View {
    let provider: DerivedProvider
    let now: Int64

    var body: some View {
        let info = provider.info!
        let tight = provider.tightest
        HStack(alignment: .center, spacing: 12) {
            Ring(
                fraction: (tight?.remaining ?? 0) / 100,
                colors: tight.map { ringGradient($0, info) } ?? info.gradient,
                dimmed: tight.map { isDimmed(provider, $0) } ?? true,
                size: 52, lineWidth: 6
            ) {
                LogoImage(info: info, size: 24)
            }
            VStack(alignment: .leading, spacing: 2) {
                HStack(spacing: 6) {
                    Text(info.name).font(.system(size: 13, weight: .semibold))
                    StatusPill(provider: provider).scaleEffect(0.85, anchor: .leading)
                }
                if let tight {
                    HStack(alignment: .lastTextBaseline, spacing: 4) {
                        Text(formatPercent(tight.remaining))
                            .font(.system(size: 26, weight: .bold, design: .rounded))
                            .monospacedDigit()
                        Text("left · \(tight.shortLabel)").font(.caption).foregroundStyle(.secondary)
                    }
                    Text(compactResetText(tight, now: now)).font(.caption).monospacedDigit()
                    if let others = otherWindowsSummary(provider) {
                        Text(others).font(.caption2).foregroundStyle(.secondary)
                    }
                } else {
                    Text(guiMessage(provider) ?? "No data")
                        .font(.caption).foregroundStyle(.secondary)
                        .frame(maxWidth: 180, alignment: .leading)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
        }
        .accessibilityElement(children: .combine)
    }
}

/// Detailed: header per provider, then one ring per window with reset information.
struct DetailedBlock: View {
    let provider: DerivedProvider
    let now: Int64

    var body: some View {
        let info = provider.info!
        let tint = Color(hex: info.gradient.1)
        VStack(alignment: .leading, spacing: 12) {
            HStack(spacing: 8) {
                LogoImage(info: info, size: 18)
                Text(info.name).font(.system(size: 14, weight: .semibold))
                if let plan = provider.plan {
                    Text(plan.capitalized)
                        .font(.caption2.weight(.semibold))
                        .padding(.horizontal, 6).padding(.vertical, 1)
                        .background(Capsule().fill(Color.white.opacity(0.12)))
                }
                Spacer()
                StatusPill(provider: provider)
            }
            if provider.windows.isEmpty {
                Text(guiMessage(provider) ?? "No data").font(.caption).foregroundStyle(.secondary)
            } else {
                HStack(alignment: .top, spacing: 12) {
                    ForEach(provider.windows) { w in
                        let reset = detailedResetText(w, now: now)
                        VStack(spacing: 3) {
                            Ring(
                                fraction: w.remaining / 100, colors: ringGradient(w, info),
                                dimmed: isDimmed(provider, w), size: 84, lineWidth: 8
                            ) {
                                VStack(spacing: 0) {
                                    Text(formatPercent(w.remaining))
                                        .font(.system(size: 20, weight: .bold, design: .rounded))
                                        .monospacedDigit()
                                    Text("left").font(.caption2).foregroundStyle(.secondary)
                                }
                            }
                            Text(w.label).font(.caption.weight(.semibold)).padding(.top, 4)
                            Text(reset.when).font(.caption).monospacedDigit()
                            if !reset.at.isEmpty {
                                Text(reset.at).font(.caption2).foregroundStyle(.secondary)
                            }
                        }
                        .frame(maxWidth: .infinity)
                        .accessibilityElement(children: .combine)
                    }
                }
                if provider.state != "fresh", let msg = guiMessage(provider) {
                    Text(msg).font(.caption).foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
        }
        .padding(12)
        .background(
            RoundedRectangle(cornerRadius: 16, style: .continuous)
                .fill(LinearGradient(
                    colors: [tint.opacity(0.22), tint.opacity(0.06)],
                    startPoint: .topLeading, endPoint: .bottomTrailing)))
    }
}

struct LogoImage: View {
    let info: ProviderInfo
    let size: CGFloat

    var body: some View {
        Group {
            if let img = Logos.image(info.icon) {
                Image(nsImage: img).resizable().interpolation(.high)
            } else {
                Text(String(info.name.prefix(1))).font(.system(size: size * 0.7, weight: .bold))
            }
        }
        .frame(width: size, height: size)
        .accessibilityHidden(true)
    }
}
