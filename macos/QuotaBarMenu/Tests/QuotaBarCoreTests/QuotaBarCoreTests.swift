import XCTest

@testable import QuotaBarCore

/// Shape of `quotabar status --json` (captured from the CLI, numbers only).
let reportJSON = """
    {
      "version": 1,
      "generated_at": 1796931751,
      "providers": [
        {
          "provider": "claude", "state": "fresh", "observed_at": 1796931750, "age_secs": 1,
          "source": "claude-code-statusline", "client_version": "2.1.341", "plan": null,
          "windows": [
            {"id": "five_hour", "label": "5-hour", "short_label": "5h", "used_percent": 26.0,
             "remaining_percent": 74.0, "resets_at": 1796935800, "resets_in_secs": 4049,
             "reset_pending": false},
            {"id": "seven_day", "label": "7-day", "short_label": "7d", "used_percent": 14.0,
             "remaining_percent": 86.0, "resets_at": 1797019200, "resets_in_secs": 87449,
             "reset_pending": false}
          ],
          "message": null
        },
        {
          "provider": "codex", "state": "fresh", "observed_at": 1796931752, "age_secs": 0,
          "source": "codex-app-server", "client_version": "0.175.0", "plan": "plus",
          "windows": [
            {"id": "codex.primary", "label": "5-hour", "short_label": "5h", "used_percent": 57.0,
             "remaining_percent": 43.0, "resets_at": 1796934766, "resets_in_secs": 3014,
             "reset_pending": false}
          ],
          "message": null
        },
        {
          "provider": "gemini", "state": "unsupported", "observed_at": null, "age_secs": null,
          "source": null, "client_version": null, "plan": null, "windows": [], "message": null
        }
      ]
    }
    """

final class ReportTests: XCTestCase {
    func testDecodesCLIOutput() throws {
        let r = try StatusReport.decode(Data(reportJSON.utf8))
        XCTAssertEqual(r.version, 1)
        XCTAssertEqual(r.providers.map(\.provider), ["claude", "codex", "gemini"])
        XCTAssertEqual(r.providers[1].plan, "plus")
        XCTAssertEqual(r.providers[0].windows[0].shortLabel, "5h")
        XCTAssertEqual(r.providers[0].windows[1].resetsAt, 1_797_019_200)
    }

    func testRejectsGarbage() {
        XCTAssertThrowsError(try StatusReport.decode(Data("not json".utf8)))
    }

    func testVisibleProvidersSkipsUnknownAndNotInstalled() throws {
        var r = try StatusReport.decode(Data(reportJSON.utf8))
        r.providers[1].state = "not_installed"
        XCTAssertEqual(visibleProviders(r, now: 1_796_931_760).map(\.provider), ["claude"])
    }

    func testPartialMergeKeepsOtherProviders() throws {
        let full = try StatusReport.decode(Data(reportJSON.utf8))
        let partial = StatusReport(
            version: 1, generatedAt: 1_796_931_800,
            providers: [ProviderReport(provider: "claude", state: "waiting")])
        let merged = full.merging(partial)
        XCTAssertEqual(merged.providers.map(\.provider), ["claude", "codex", "gemini"])
        XCTAssertEqual(merged.providers[0].state, "waiting")
        XCTAssertEqual(merged.providers[1].plan, "plus")
    }
}

final class DeriveTests: XCTestCase {
    func provider(observedAt: Int64, used: Double, resetsAt: Int64?) -> ProviderReport {
        ProviderReport(
            provider: "claude", state: "fresh", observedAt: observedAt,
            windows: [
                WindowReport(
                    id: "five_hour", label: "5-hour", shortLabel: "5h", usedPercent: used,
                    resetsAt: resetsAt)
            ])
    }

    func testTwentyEightUsedShowsSeventyTwoLeft() {
        let d = deriveProvider(provider(observedAt: 1000, used: 28, resetsAt: 5000), now: 1000)
        XCTAssertEqual(d.windows[0].remaining, 72)
        XCTAssertEqual(formatPercent(d.windows[0].remaining), "72%")
        XCTAssertEqual(d.windows[0].resetsIn, 4000)
    }

    func testFreshTurnsStaleAfterFiveMinutes() {
        let p = provider(observedAt: 1000, used: 10, resetsAt: 99_999)
        XCTAssertEqual(deriveProvider(p, now: 1300).state, "fresh")
        XCTAssertEqual(deriveProvider(p, now: 1301).state, "stale")
        XCTAssertEqual(statusPill(deriveProvider(p, now: 1000 + 3600)).text, "Idle · 1h 0m")
    }

    func testCrossingResetShowsPending() {
        let p = provider(observedAt: 1000, used: 90, resetsAt: 2000)
        XCTAssertFalse(deriveProvider(p, now: 1999).windows[0].pending)
        let after = deriveProvider(p, now: 2001)
        XCTAssertTrue(after.windows[0].pending)
        XCTAssertEqual(after.windows[0].resetsIn, 0)
        XCTAssertTrue(isQuiet(after))
    }

    func testRemainingIsClamped() {
        XCTAssertEqual(deriveProvider(provider(observedAt: 0, used: 120, resetsAt: nil), now: 0).windows[0].remaining, 0)
        XCTAssertEqual(deriveProvider(provider(observedAt: 0, used: -5, resetsAt: nil), now: 0).windows[0].remaining, 100)
    }

    func testTightestWindow() throws {
        let r = try StatusReport.decode(Data(reportJSON.utf8))
        let claude = deriveProvider(r.providers[0], now: 1_796_931_760)
        XCTAssertEqual(claude.tightest?.id, "five_hour")
        XCTAssertNil(tightestWindow([]))
    }

    func testLevels() {
        XCTAssertEqual(Level(remaining: 50), .ok)
        XCTAssertEqual(Level(remaining: 20), .ok)
        XCTAssertEqual(Level(remaining: 19.9), .warn)
        XCTAssertEqual(Level(remaining: 10), .warn)
        XCTAssertEqual(Level(remaining: 9), .crit)
        XCTAssertNil(Level.ok.gradient)
    }

    func testFormatting() {
        XCTAssertEqual(formatDuration(0), "0s")
        XCTAssertEqual(formatDuration(59), "59s")
        XCTAssertEqual(formatDuration(61), "1m")
        XCTAssertEqual(formatDuration(3600 + 24 * 60), "1h 24m")
        XCTAssertEqual(formatDuration(6 * 86400 + 13 * 3600 + 5), "6d 13h")
        XCTAssertEqual(formatDuration(-5), "0s")
        XCTAssertEqual(formatPercent(0.4), "<1%")
        XCTAssertEqual(formatPercent(0), "0%")
        XCTAssertEqual(formatPercent(99.9), "99%")
    }

    func testClock() {
        let utc = TimeZone(identifier: "UTC")!
        let locale = Locale(identifier: "en_GB")
        // 2026-12-10 14:50 UTC and the next day 14:00.
        let now: Int64 = 1_796_914_200
        XCTAssertEqual(formatClock(now, now: now, locale: locale, timeZone: utc), "14:50")
        let tomorrow = formatClock(now + 86400 - 3000, now: now, locale: locale, timeZone: utc)
        XCTAssertTrue(tomorrow.hasSuffix(", 14:00"), tomorrow)
        XCTAssertTrue(tomorrow.contains("11"), tomorrow)
    }

    func testGuiMessages() {
        let signedOut = deriveProvider(ProviderReport(provider: "codex", state: "unauthorized"), now: 0)
        XCTAssertEqual(guiMessage(signedOut), "Signed out of Codex. Run `codex login` in a terminal, then refresh.")
        XCTAssertEqual(statusPill(signedOut).kind, .bad)
        let waiting = deriveProvider(ProviderReport(provider: "claude", state: "waiting"), now: 0)
        XCTAssertTrue(guiMessage(waiting)!.contains("quotabar setup claude"))
        let fresh = deriveProvider(ProviderReport(provider: "claude", state: "fresh", message: "x"), now: 0)
        XCTAssertEqual(guiMessage(fresh), "x")
    }
}

final class WidgetHelperTests: XCTestCase {
    let claude = ProviderInfo.all["claude"]!

    func window(_ remaining: Double, resetsAt: Int64?, pending: Bool = false, id: String = "five_hour") -> DerivedWindow {
        DerivedWindow(
            id: id, label: "5-hour", shortLabel: id == "five_hour" ? "5h" : "7d",
            remaining: remaining, resetsAt: resetsAt, resetsIn: nil, pending: pending)
    }

    func testRingGradientFollowsLevel() {
        XCTAssertEqual(ringGradient(window(50, resetsAt: nil), claude).0, "#F0A285")
        XCTAssertEqual(ringGradient(window(15, resetsAt: nil), claude).1, "#F5A524")
        XCTAssertEqual(ringGradient(window(5, resetsAt: nil), claude).1, "#E5484D")
    }

    func testDimmed() {
        let fresh = deriveProvider(ProviderReport(provider: "claude", state: "fresh"), now: 0)
        let error = deriveProvider(ProviderReport(provider: "claude", state: "error"), now: 0)
        XCTAssertFalse(isDimmed(fresh, window(50, resetsAt: nil)))
        XCTAssertTrue(isDimmed(fresh, window(50, resetsAt: nil, pending: true)))
        XCTAssertTrue(isDimmed(error, window(50, resetsAt: nil)))
    }

    func testResetTexts() {
        XCTAssertEqual(compactResetText(window(50, resetsAt: nil), now: 100), "Reset time unavailable")
        XCTAssertEqual(compactResetText(window(50, resetsAt: 100), now: 100), "Reset pending")
        XCTAssertEqual(compactResetText(window(50, resetsAt: 100 + 5040), now: 100), "Resets in 1h 24m")
        XCTAssertEqual(detailedResetText(window(50, resetsAt: nil), now: 0).when, "reset unknown")
        XCTAssertEqual(detailedResetText(window(50, resetsAt: 50), now: 60).when, "reset pending")
        let d = detailedResetText(window(50, resetsAt: 1_796_914_200 + 120), now: 1_796_914_200)
        XCTAssertEqual(d.when, "in 2m")
        XCTAssertFalse(d.at.isEmpty)
    }

    func testOtherWindowsSummary() throws {
        let r = try StatusReport.decode(Data(reportJSON.utf8))
        XCTAssertEqual(otherWindowsSummary(deriveProvider(r.providers[0], now: 1_796_931_760)), "7d 86%")
        XCTAssertNil(otherWindowsSummary(deriveProvider(r.providers[1], now: 1_796_931_760)))
    }
}

final class CLITests: XCTestCase {
    func testAugmentedPathPrependsInstallDirsOnce() {
        let p = QuotaBarCLI.augmentedPath(current: "/usr/bin:/bin:/opt/homebrew/bin", home: "/Users/a")
        XCTAssertEqual(
            p, "/Users/a/.local/bin:/Users/a/.cargo/bin:/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin")
        XCTAssertTrue(QuotaBarCLI.augmentedPath(current: nil, home: "/h").hasSuffix("/usr/sbin:/sbin"))
    }

    func testFindUsesFirstExecutable() {
        let found = QuotaBarCLI.find(
            environment: ["HOME": "/Users/a", "PATH": "/usr/bin"],
            isExecutable: { $0 == "/opt/homebrew/bin/quotabar" || $0 == "/usr/bin/quotabar" })
        XCTAssertEqual(found, "/opt/homebrew/bin/quotabar")
        XCTAssertNil(QuotaBarCLI.find(environment: ["HOME": "/h"], isExecutable: { _ in false }))
    }

    func testStateDir() {
        XCTAssertEqual(QuotaBarCLI.stateDir(environment: ["HOME": "/Users/a"]), "/Users/a/.local/state/quotabar")
        XCTAssertEqual(QuotaBarCLI.stateDir(environment: ["XDG_STATE_HOME": "/s"]), "/s/quotabar")
        XCTAssertEqual(QuotaBarCLI.stateDir(environment: ["QUOTABAR_STATE_DIR": "/q", "HOME": "/h"]), "/q")
    }
}
