import Foundation

// Port of the pure helpers in gnome-extension/quotabar@quotabar.local/common.js.
// Keep the two in step.

public let staleAfterSeconds: Int64 = 300

public struct ProviderInfo: Sendable {
    public let id: String
    public let name: String
    public let icon: String
    public let via: String
    /// Light and dark end of the bar gradient, as hex.
    public let gradient: (String, String)
    public let usageURL: URL
    public let idleHint: String?

    public static let order = ["claude", "codex"]

    public static let all: [String: ProviderInfo] = [
        "claude": ProviderInfo(
            id: "claude", name: "Claude", icon: "claude", via: "via Claude Code",
            gradient: ("#F0A285", "#D97757"),
            usageURL: URL(string: "https://claude.ai/settings/usage")!,
            idleHint: "Updates while you use Claude Code."),
        "codex": ProviderInfo(
            id: "codex", name: "Codex", icon: "codex", via: "via Codex",
            gradient: ("#ABA1FF", "#4F5BFF"),
            usageURL: URL(string: "https://chatgpt.com/codex/settings/usage")!,
            idleHint: nil),
    ]
}

public enum Level: String, Sendable {
    case ok, warn, crit

    public init(remaining: Double) {
        if remaining < 10 {
            self = .crit
        } else if remaining < 20 {
            self = .warn
        } else {
            self = .ok
        }
    }

    /// Bar gradient override for low allowance; nil keeps the provider's colors.
    public var gradient: (String, String)? {
        switch self {
        case .ok: return nil
        case .warn: return ("#FFD27A", "#F5A524")
        case .crit: return ("#FF8A80", "#E5484D")
        }
    }
}

public struct DerivedWindow: Equatable, Sendable, Identifiable {
    public let id: String
    public let label: String
    public let shortLabel: String
    public let remaining: Double
    public let resetsAt: Int64?
    public let resetsIn: Int64?
    /// The forecast reset passed, but no newer observation confirms it.
    public let pending: Bool
}

public struct DerivedProvider: Equatable, Sendable, Identifiable {
    public var id: String { provider }
    public let provider: String
    public let state: String
    public let age: Int64?
    public let plan: String?
    public let message: String?
    public let windows: [DerivedWindow]

    public var info: ProviderInfo? { ProviderInfo.all[provider] }
    public var tightest: DerivedWindow? { tightestWindow(windows) }
}

/// Recompute everything time-dependent from the raw report, so the view stays honest
/// between CLI runs: staleness, remaining time and pending resets.
public func deriveProvider(_ p: ProviderReport, now: Int64) -> DerivedProvider {
    var state = p.state
    let age = p.observedAt.map { max(0, now - $0) }
    if state == "fresh", let age, age > staleAfterSeconds {
        state = "stale"
    }
    let windows = p.windows.map { w -> DerivedWindow in
        let remaining = min(100, max(0, 100 - w.usedPercent))
        var pending = false
        if let r = w.resetsAt, let observed = p.observedAt {
            pending = r <= now && r > observed
        }
        return DerivedWindow(
            id: w.id, label: w.label, shortLabel: w.shortLabel, remaining: remaining,
            resetsAt: w.resetsAt, resetsIn: w.resetsAt.map { max(0, $0 - now) },
            pending: pending)
    }
    return DerivedProvider(
        provider: p.provider, state: state, age: age, plan: p.plan, message: p.message,
        windows: windows)
}

/// Providers worth showing: known ones that are installed, in display order.
public func visibleProviders(_ report: StatusReport?, now: Int64) -> [DerivedProvider] {
    (report?.providers ?? [])
        .filter { ProviderInfo.all[$0.provider] != nil && $0.state != "not_installed" }
        .map { deriveProvider($0, now: now) }
}

/// The binding constraint: the window with the least allowance left.
public func tightestWindow(_ windows: [DerivedWindow]) -> DerivedWindow? {
    var best: DerivedWindow?
    for w in windows where best == nil || w.remaining < best!.remaining {
        best = w
    }
    return best
}

public func formatDuration(_ secs: Int64) -> String {
    let s = max(0, secs)
    let d = s / 86400
    let h = (s % 86400) / 3600
    let m = (s % 3600) / 60
    if d > 0 { return "\(d)d \(h)h" }
    if h > 0 { return "\(h)h \(m)m" }
    if m > 0 { return "\(m)m" }
    return "\(s)s"
}

public func formatPercent(_ p: Double) -> String {
    if p > 0 && p < 1 { return "<1%" }
    return "\(Int(p.rounded(.down)))%"
}

/// True when the provider's values should be drawn muted (not current).
public func isQuiet(_ p: DerivedProvider) -> Bool {
    ["stale", "unauthorized", "error"].contains(p.state) || (p.tightest?.pending ?? false)
}

/// The CLI's messages are written for a terminal; the GUI uses its own wording.
public func guiMessage(_ p: DerivedProvider) -> String? {
    let name = p.info?.name ?? p.provider
    switch p.state {
    case "unauthorized":
        return p.provider == "codex"
            ? "Signed out of Codex. Run `codex login` in a terminal, then refresh."
            : "Signed out of \(name)."
    case "waiting":
        return p.provider == "claude"
            ? "No data yet. Run `quotabar setup claude`, then send a message in Claude Code."
            : "Waiting for the first reading."
    case "unsupported":
        return "\(name) does not report usage limits for this account."
    case "error":
        return p.windows.isEmpty
            ? "Could not read \(name) usage."
            : "Could not refresh \(name); showing the last known values."
    default:
        return p.message
    }
}

public enum PillKind: String, Sendable { case live, idle, bad }

/// Status pill text and style.
public func statusPill(_ p: DerivedProvider) -> (text: String, kind: PillKind) {
    switch p.state {
    case "fresh": return ("● Live", .live)
    case "stale": return ("Idle · \(formatDuration(p.age ?? 0))", .idle)
    case "waiting": return ("Waiting", .idle)
    case "unauthorized": return ("Signed out", .bad)
    case "error": return ("Error", .bad)
    case "unsupported": return ("Unavailable", .idle)
    default: return (p.state, .idle)
    }
}

/// "14:50" today, "Fri 11 Dec, 14:00" on other days. Follows the user's 12h/24h setting.
public func formatClock(
    _ ts: Int64, now: Int64, locale: Locale = .current, timeZone: TimeZone = .current
) -> String {
    var cal = Calendar(identifier: .gregorian)
    cal.timeZone = timeZone
    let date = Date(timeIntervalSince1970: TimeInterval(ts))
    let today = Date(timeIntervalSince1970: TimeInterval(now))
    let time = DateFormatter()
    time.locale = locale
    time.timeZone = timeZone
    time.setLocalizedDateFormatFromTemplate("jmm")
    if cal.isDate(date, inSameDayAs: today) {
        return time.string(from: date)
    }
    let day = DateFormatter()
    day.locale = locale
    day.timeZone = timeZone
    day.setLocalizedDateFormatFromTemplate("EEEdMMM")
    return "\(day.string(from: date)), \(time.string(from: date))"
}

// MARK: Desktop widget (port of desktopWidget.js helpers)

/// Ring colors: warning/critical override the provider's own gradient.
public func ringGradient(_ w: DerivedWindow, _ info: ProviderInfo) -> (String, String) {
    Level(remaining: w.remaining).gradient ?? info.gradient
}

/// Rings are drawn faded when the value is not current.
public func isDimmed(_ p: DerivedProvider, _ w: DerivedWindow) -> Bool {
    w.pending || ["unauthorized", "error"].contains(p.state)
}

/// Compact layout line under the big number.
public func compactResetText(_ w: DerivedWindow, now: Int64) -> String {
    guard let r = w.resetsAt else { return "Reset time unavailable" }
    if r <= now { return "Reset pending" }
    return "Resets in \(formatDuration(r - now))"
}

/// Detailed layout: countdown and clock time under each ring.
public func detailedResetText(_ w: DerivedWindow, now: Int64) -> (when: String, at: String) {
    guard let r = w.resetsAt else { return ("reset unknown", "") }
    if r <= now { return ("reset pending", "") }
    return ("in \(formatDuration(r - now))", formatClock(r, now: now))
}

/// Compact layout: the windows other than the tightest, e.g. "7d 86%".
public func otherWindowsSummary(_ p: DerivedProvider) -> String? {
    guard let tight = p.tightest else { return nil }
    let others = p.windows.filter { $0.id != tight.id }
        .map { "\($0.shortLabel) \(formatPercent($0.remaining))" }
    return others.isEmpty ? nil : others.joined(separator: "  ·  ")
}
