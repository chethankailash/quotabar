import AppKit
import QuotaBarCore
import SwiftUI

/// Provider logos: Contents/Resources of the app bundle (scripts/install-macos.sh copies
/// them there), or QUOTABAR_ICON_DIR when running the bare binary during development.
enum Logos {
    private static var cache: [String: NSImage] = [:]

    static func image(_ name: String) -> NSImage? {
        if let img = cache[name] { return img }
        var url = Bundle.main.url(forResource: name, withExtension: "png")
        if url == nil, let dir = ProcessInfo.processInfo.environment["QUOTABAR_ICON_DIR"] {
            url = URL(fileURLWithPath: dir).appendingPathComponent("\(name).png")
        }
        guard let url, let img = NSImage(contentsOf: url) else { return nil }
        cache[name] = img
        return img
    }
}

extension Color {
    init(hex: String) {
        let n = UInt32(hex.dropFirst(), radix: 16) ?? 0
        self.init(
            red: Double((n >> 16) & 255) / 255, green: Double((n >> 8) & 255) / 255,
            blue: Double(n & 255) / 255)
    }
}

struct PopoverView: View {
    @ObservedObject var model: Model
    @ObservedObject var widgetSettings: WidgetSettings
    let quit: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            header
            let providers = model.providers
            if providers.isEmpty {
                Text(model.error ?? (model.fetching ? "Reading usage…" : "No supported tools found. Install Claude Code or Codex."))
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
            ForEach(providers) { p in
                ProviderCard(provider: p, now: model.now)
            }
            Divider()
            Toggle("Show on desktop", isOn: $widgetSettings.enabled)
                .toggleStyle(.switch)
            if widgetSettings.enabled {
                Toggle("Detailed desktop layout", isOn: $widgetSettings.detailed)
                    .toggleStyle(.switch)
            }
            Toggle("Open at login", isOn: Binding(
                get: { model.opensAtLogin }, set: { model.setOpensAtLogin($0) }))
                .toggleStyle(.switch)
            if let e = model.loginItemError {
                Text(e).font(.caption).foregroundStyle(.red)
            }
            HStack {
                Spacer()
                Button("Quit QuotaBar", action: quit)
                    .buttonStyle(.borderless)
                    .keyboardShortcut("q")
            }
        }
        .padding(16)
        .frame(width: 340)
    }

    private var header: some View {
        HStack(alignment: .center) {
            VStack(alignment: .leading, spacing: 2) {
                Text("Usage limits").font(.headline)
                Text(subtitle).font(.caption).foregroundStyle(.secondary)
            }
            Spacer()
            Button {
                model.fetch(refresh: true)
            } label: {
                if model.fetching {
                    ProgressView().controlSize(.small)
                } else {
                    Image(systemName: "arrow.clockwise")
                }
            }
            .buttonStyle(.borderless)
            .disabled(model.fetching)
            .help("Refresh now")
            .accessibilityLabel("Refresh")
        }
    }

    private var subtitle: String {
        if let e = model.error, model.report != nil { return e }
        if model.fetching && model.lastSuccess == nil { return "Checking…" }
        guard let t = model.lastSuccess else { return "Not checked yet" }
        let age = max(0, model.now - t)
        return age < 5 ? "Checked just now" : "Checked \(formatDuration(age)) ago"
    }
}

struct ProviderCard: View {
    let provider: DerivedProvider
    let now: Int64
    @Environment(\.colorScheme) private var scheme

    var body: some View {
        let info = provider.info!
        let tint = Color(hex: info.gradient.1)
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 10) {
                logo(info)
                VStack(alignment: .leading, spacing: 1) {
                    HStack(spacing: 6) {
                        Text(info.name).font(.system(.title3, weight: .semibold))
                        if let plan = provider.plan {
                            Text(plan.capitalized)
                                .font(.caption2.weight(.semibold))
                                .padding(.horizontal, 6).padding(.vertical, 1)
                                .background(Capsule().fill(Color.primary.opacity(0.1)))
                        }
                    }
                    Text(info.via).font(.caption).foregroundStyle(.secondary)
                }
                Spacer()
                StatusPill(provider: provider)
            }
            ForEach(provider.windows) { w in
                WindowRow(window: w, gradient: info.gradient, now: now)
            }
            if let msg = guiMessage(provider) {
                Text(msg).font(.caption).foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            } else if provider.state == "stale", let hint = info.idleHint {
                Text(hint).font(.caption).foregroundStyle(.secondary)
            }
            HStack {
                Spacer()
                Link("Usage settings ↗", destination: info.usageURL)
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
        }
        .padding(14)
        .background(
            RoundedRectangle(cornerRadius: 14, style: .continuous)
                .fill(LinearGradient(
                    colors: [tint.opacity(scheme == .dark ? 0.22 : 0.12), tint.opacity(0.04)],
                    startPoint: .topLeading, endPoint: .bottomTrailing)))
        .overlay(
            RoundedRectangle(cornerRadius: 14, style: .continuous)
                .strokeBorder(tint.opacity(0.3), lineWidth: 1))
        .opacity(isQuiet(provider) ? 0.75 : 1)
        .accessibilityElement(children: .contain)
        .accessibilityLabel(info.name)
    }

    @ViewBuilder private func logo(_ info: ProviderInfo) -> some View {
        Group {
            if let img = Logos.image(info.icon) {
                Image(nsImage: img).resizable().interpolation(.high).padding(6)
            } else {
                Text(String(info.name.prefix(1))).font(.headline)
            }
        }
        .frame(width: 34, height: 34)
        .background(RoundedRectangle(cornerRadius: 9).fill(Color(hex: info.gradient.1).opacity(0.15)))
        .accessibilityHidden(true)
    }
}

struct StatusPill: View {
    let provider: DerivedProvider

    var body: some View {
        let pill = statusPill(provider)
        let color: Color = switch pill.kind {
        case .live: .green
        case .idle: .secondary
        case .bad: .red
        }
        Text(pill.text)
            .font(.caption.weight(.medium))
            .foregroundStyle(color)
            .padding(.horizontal, 8).padding(.vertical, 2)
            .background(Capsule().fill(color.opacity(0.14)))
    }
}

struct WindowRow: View {
    let window: DerivedWindow
    let gradient: (String, String)
    let now: Int64

    var body: some View {
        let level = Level(remaining: window.remaining)
        let colors = level.gradient ?? gradient
        VStack(alignment: .leading, spacing: 5) {
            HStack(alignment: .firstTextBaseline) {
                Text(window.label).font(.callout)
                Spacer()
                Text(formatPercent(window.remaining))
                    .font(.system(.title2, design: .rounded).weight(.bold))
                    .monospacedDigit()
                Text("left").font(.caption).foregroundStyle(.secondary)
            }
            GeometryReader { geo in
                ZStack(alignment: .leading) {
                    Capsule().fill(Color.primary.opacity(0.12))
                    Capsule()
                        .fill(LinearGradient(
                            colors: [Color(hex: colors.0), Color(hex: colors.1)],
                            startPoint: .leading, endPoint: .trailing))
                        .frame(width: max(0, geo.size.width * window.remaining / 100))
                }
            }
            .frame(height: 7)
            HStack {
                if window.pending {
                    Text("Reset pending").font(.caption).foregroundStyle(.secondary)
                } else if let r = window.resetsAt {
                    Text("Resets \(formatClock(r, now: now))").font(.caption).foregroundStyle(.secondary)
                    Spacer()
                    Text("in \(formatDuration(window.resetsIn ?? 0))")
                        .font(.caption.weight(.semibold)).monospacedDigit()
                } else {
                    Text("Reset time unknown").font(.caption).foregroundStyle(.secondary)
                }
            }
        }
        .accessibilityElement(children: .ignore)
        .accessibilityLabel("\(window.label): \(formatPercent(window.remaining)) left")
    }
}
