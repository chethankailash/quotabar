import Foundation
import QuotaBarCore
import ServiceManagement

/// Same refresh scheme as the GNOME extension (extension.js):
/// - Claude: a file watcher on the state directory picks up each sample the Claude Code
///   hook writes, then reads only Claude (cheap, no Codex start).
/// - Codex: full status every 120 s and when the popover opens (the CLI caches and backs
///   off by itself, so this never hammers Codex).
@MainActor
final class Model: ObservableObject {
    static let pollSeconds: TimeInterval = 120
    static let popoverMinGap: Int64 = 15

    @Published private(set) var report: StatusReport?
    @Published private(set) var error: String?
    @Published private(set) var fetching = false
    @Published private(set) var lastSuccess: Int64?
    /// Ticks every second while the popover or desktop widget is visible.
    @Published private(set) var now: Int64 = Model.clock()
    @Published private(set) var loginItemError: String?

    /// Called after every change that affects the menu bar label.
    var onChange: (() -> Void)?

    private let binary: String?
    private let stateDir = QuotaBarCLI.stateDir()
    private var lastFullFetch: Int64 = 0
    private var pollTimer: Timer?
    private var labelTimer: Timer?
    private var tickTimer: Timer?
    private var tickReasons = Set<String>()
    private var watcher: DispatchSourceFileSystemObject?
    private var claudeDebounce: Task<Void, Never>?

    static func clock() -> Int64 { Int64(Date().timeIntervalSince1970) }

    init() {
        binary = QuotaBarCLI.find()
    }

    var providers: [DerivedProvider] { visibleProviders(report, now: now) }

    func start() {
        fetch()
        watchStateDir()
        pollTimer = Timer.scheduledTimer(withTimeInterval: Self.pollSeconds, repeats: true) {
            [weak self] _ in
            Task { @MainActor in
                self?.watchStateDir()  // the directory may appear after first launch
                self?.fetch()
            }
        }
        // Re-evaluate staleness in the menu bar without running anything.
        labelTimer = Timer.scheduledTimer(withTimeInterval: 30, repeats: true) { [weak self] _ in
            Task { @MainActor in self?.touch() }
        }
    }

    func popoverOpened() {
        touch()
        startTicking("popover")
        if Self.clock() - lastFullFetch >= Self.popoverMinGap { fetch() }
    }

    func popoverClosed() {
        stopTicking("popover")
    }

    /// Countdowns tick every second while anything that shows them is visible.
    func startTicking(_ reason: String) {
        tickReasons.insert(reason)
        now = Self.clock()
        guard tickTimer == nil else { return }
        tickTimer = Timer.scheduledTimer(withTimeInterval: 1, repeats: true) { [weak self] _ in
            Task { @MainActor in self?.now = Model.clock() }
        }
    }

    func stopTicking(_ reason: String) {
        tickReasons.remove(reason)
        guard tickReasons.isEmpty else { return }
        tickTimer?.invalidate()
        tickTimer = nil
    }

    private func touch() {
        now = Self.clock()
        onChange?()
    }

    // MARK: Fetching

    func fetch(provider: String? = nil, refresh: Bool = false) {
        guard let binary else {
            error = "QuotaBar CLI not found. Put `quotabar` in ~/.local/bin."
            touch()
            return
        }
        let partial = provider != nil
        if !partial {
            if fetching { return }
            fetching = true
            lastFullFetch = Self.clock()
        }
        Task.detached(priority: .utility) {
            let result = Result { try QuotaBarCLI.status(binary: binary, provider: provider, refresh: refresh) }
            await MainActor.run { self.finish(result, partial: partial) }
        }
    }

    private func finish(_ result: Result<StatusReport, Error>, partial: Bool) {
        if !partial { fetching = false }
        switch result {
        case .success(let r):
            report = (partial && report != nil) ? report!.merging(r) : r
            error = nil
            lastSuccess = Self.clock()
        case .failure:
            error = "Could not read QuotaBar status."
        }
        touch()
    }

    // MARK: Claude updates

    private func watchStateDir() {
        guard watcher == nil else { return }
        let fd = open(stateDir, O_EVTONLY)
        guard fd >= 0 else { return }  // not created yet; the poll retries
        let source = DispatchSource.makeFileSystemObjectSource(
            fileDescriptor: fd, eventMask: [.write, .rename, .delete], queue: .main)
        source.setEventHandler { [weak self, weak source] in
            let events = source?.data ?? []
            Task { @MainActor in self?.stateDirChanged(events) }
        }
        source.setCancelHandler { close(fd) }
        source.resume()
        watcher = source
    }

    private func stateDirChanged(_ events: DispatchSource.FileSystemEvent) {
        if events.contains(.delete) || events.contains(.rename) {
            // Directory removed (e.g. `quotabar purge`): watch again once it is back.
            watcher?.cancel()
            watcher = nil
            return
        }
        claudeChanged()
    }

    /// The hook replaces claude.json atomically (and appends history), so several events
    /// arrive per sample: read once they settle.
    private func claudeChanged() {
        claudeDebounce?.cancel()
        claudeDebounce = Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: 400_000_000)
            guard !Task.isCancelled else { return }
            self?.fetch(provider: "claude")
        }
    }

    // MARK: Login item

    var opensAtLogin: Bool {
        SMAppService.mainApp.status == .enabled
    }

    func setOpensAtLogin(_ on: Bool) {
        do {
            if on {
                try SMAppService.mainApp.register()
            } else {
                try SMAppService.mainApp.unregister()
            }
            loginItemError = nil
        } catch {
            loginItemError = "Could not change the login item: \(error.localizedDescription)"
        }
        objectWillChange.send()
    }
}
