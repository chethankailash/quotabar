import Foundation

/// Locating and running the `quotabar` CLI from a GUI app.
public enum QuotaBarCLI {
    /// Apps started from Finder or at login get a minimal PATH (/usr/bin:/bin:...), so the
    /// CLI would not find `codex`, `claude` or `node`. Prepend the usual install locations.
    public static func augmentedPath(current: String?, home: String) -> String {
        let extra = [
            "\(home)/.local/bin",
            "\(home)/.cargo/bin",
            "/opt/homebrew/bin",
            "/usr/local/bin",
        ]
        let existing = (current ?? "/usr/bin:/bin:/usr/sbin:/sbin")
            .split(separator: ":").map(String.init).filter { !$0.isEmpty }
        var seen = Set<String>()
        return (extra + existing).filter { seen.insert($0).inserted }.joined(separator: ":")
    }

    /// Absolute path of `quotabar`, searching the augmented PATH.
    public static func find(
        environment: [String: String] = ProcessInfo.processInfo.environment,
        isExecutable: (String) -> Bool = { FileManager.default.isExecutableFile(atPath: $0) }
    ) -> String? {
        let home = environment["HOME"] ?? NSHomeDirectory()
        let path = augmentedPath(current: environment["PATH"], home: home)
        return path.split(separator: ":")
            .map { "\($0)/quotabar" }
            .first(where: isExecutable)
    }

    public static func stateDir(
        environment: [String: String] = ProcessInfo.processInfo.environment
    ) -> String {
        if let d = environment["QUOTABAR_STATE_DIR"], !d.isEmpty { return d }
        if let d = environment["XDG_STATE_HOME"], !d.isEmpty { return "\(d)/quotabar" }
        let home = environment["HOME"] ?? NSHomeDirectory()
        return "\(home)/.local/state/quotabar"
    }

    public enum Failure: Error, Equatable {
        case launch(String)
        case badOutput
    }

    /// Run `quotabar status --json` and parse it. Blocking: call off the main thread.
    /// Exit codes 0/1/2 all print a report, so the output decides, not the status.
    public static func status(
        binary: String, provider: String? = nil, refresh: Bool = false
    ) throws -> StatusReport {
        var args = ["status", "--json"]
        if let provider { args += ["--provider", provider] }
        if refresh { args.append("--refresh") }

        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: binary)
        proc.arguments = args
        var env = ProcessInfo.processInfo.environment
        env["PATH"] = augmentedPath(current: env["PATH"], home: env["HOME"] ?? NSHomeDirectory())
        proc.environment = env
        let out = Pipe()
        proc.standardOutput = out
        proc.standardError = FileHandle.nullDevice
        proc.standardInput = FileHandle.nullDevice
        do {
            try proc.run()
        } catch {
            throw Failure.launch(error.localizedDescription)
        }
        let data = out.fileHandleForReading.readDataToEndOfFile()
        proc.waitUntilExit()
        guard let report = try? StatusReport.decode(data) else { throw Failure.badOutput }
        return report
    }
}
