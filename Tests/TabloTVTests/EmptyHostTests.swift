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
}
