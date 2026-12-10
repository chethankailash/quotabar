import Foundation

/// The `quotabar status --json` report (see src/status.rs). Keys are snake_case in JSON.
public struct StatusReport: Codable, Equatable, Sendable {
    public var version: Int
    public var generatedAt: Int64
    public var providers: [ProviderReport]

    public init(version: Int, generatedAt: Int64, providers: [ProviderReport]) {
        self.version = version
        self.generatedAt = generatedAt
        self.providers = providers
    }

    public static func decode(_ data: Data) throws -> StatusReport {
        let decoder = JSONDecoder()
        decoder.keyDecodingStrategy = .convertFromSnakeCase
        return try decoder.decode(StatusReport.self, from: data)
    }

    /// Replace the providers present in `partial`, keep the others (a `--provider` read).
    public func merging(_ partial: StatusReport) -> StatusReport {
        var byId: [String: ProviderReport] = [:]
        for p in providers { byId[p.provider] = p }
        for p in partial.providers { byId[p.provider] = p }
        let ordered = ProviderInfo.order.compactMap { byId[$0] }
        let extra = byId.values.filter { !ProviderInfo.order.contains($0.provider) }
        return StatusReport(
            version: partial.version, generatedAt: partial.generatedAt,
            providers: ordered + extra.sorted { $0.provider < $1.provider })
    }
}

public struct ProviderReport: Codable, Equatable, Sendable {
    public var provider: String
    /// fresh, stale, waiting, unsupported, unauthorized, not_installed, error
    public var state: String
    public var observedAt: Int64?
    public var ageSecs: Int64?
    public var source: String?
    public var clientVersion: String?
    public var plan: String?
    public var windows: [WindowReport]
    public var message: String?

    public init(
        provider: String, state: String, observedAt: Int64? = nil, ageSecs: Int64? = nil,
        source: String? = nil, clientVersion: String? = nil, plan: String? = nil,
        windows: [WindowReport] = [], message: String? = nil
    ) {
        self.provider = provider
        self.state = state
        self.observedAt = observedAt
        self.ageSecs = ageSecs
        self.source = source
        self.clientVersion = clientVersion
        self.plan = plan
        self.windows = windows
        self.message = message
    }
}

public struct WindowReport: Codable, Equatable, Sendable {
    public var id: String
    public var label: String
    public var shortLabel: String
    public var usedPercent: Double
    public var remainingPercent: Double
    public var resetsAt: Int64?
    public var resetsInSecs: Int64?
    public var resetPending: Bool

    public init(
        id: String, label: String, shortLabel: String, usedPercent: Double,
        resetsAt: Int64?, resetPending: Bool = false
    ) {
        self.id = id
        self.label = label
        self.shortLabel = shortLabel
        self.usedPercent = usedPercent
        self.remainingPercent = max(0, min(100, 100 - usedPercent))
        self.resetsAt = resetsAt
        self.resetsInSecs = nil
        self.resetPending = resetPending
    }
}
