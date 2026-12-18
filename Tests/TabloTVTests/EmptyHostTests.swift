import Testing
@testable import TabloTV

/// There's no default Tablo address: until the user enters one, loads are
/// skipped quietly instead of surfacing "not a valid address" errors.
@MainActor
struct EmptyHostTests {
    @Test func refreshWithNoHostIsNotAnError() async {
        let model = AppModel()
        await model.refresh(host: "").value
        #expect(model.errorMessage == nil)
        #expect(model.isLoading == false)
        #expect(model.serverInfo == nil)
        #expect(model.channels.isEmpty)
        #expect(model.recordings.isEmpty)
    }

    @Test func scheduleWithNoHostIsEmptyNotAnError() async {
        let model = AppModel()
        await model.refresh(host: "  ").value
        await model.loadUpcoming()
        #expect(model.upcomingError == nil)
        #expect(model.upcoming.isEmpty)
        #expect(model.isUpcomingLoading == false)
    }

    /// Clearing the address drops the previous device's schedule error (and,
    /// via the same branch, cancels any schedule load still in flight).
    @Test func clearingTheHostClearsAStaleScheduleError() async {
        let model = AppModel()
        // "::" is non-empty but sanitizes to no host, so the load fails fast
        // with an error, standing in for a real device that failed.
        await model.refresh(host: "::").value
        await model.loadUpcoming()
        #expect(model.upcomingError != nil)

        await model.refresh(host: "").value
        #expect(model.upcomingError == nil)
        #expect(model.upcoming.isEmpty)
    }
}
