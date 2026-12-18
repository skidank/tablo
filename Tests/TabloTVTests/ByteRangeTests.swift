import Foundation
import Testing
@testable import TabloTV

/// Byte ranges arrive from the network (the device's playlists, and any local
/// process hitting the live proxy). Out-of-bounds values must be rejected, not
/// passed on to offset arithmetic that traps on overflow.
struct ByteRangeTests {
    @Test func parsesLengthAndOffset() throws {
        let r = try #require(TabloClient.parseByteRange("#EXT-X-BYTERANGE:1316@4096"))
        #expect(r.length == 1316)
        #expect(r.offset == 4096)
    }

    @Test func offsetIsOptional() throws {
        let r = try #require(TabloClient.parseByteRange("#EXT-X-BYTERANGE:1316"))
        #expect(r.length == 1316)
        #expect(r.offset == nil)
    }

    @Test(arguments: [
        "#EXT-X-BYTERANGE:9223372036854775807@0",   // length near Int.max
        "#EXT-X-BYTERANGE:1316@9223372036854775807", // offset near Int.max
        "#EXT-X-BYTERANGE:0@0",
        "#EXT-X-BYTERANGE:-5@0",
        "#EXT-X-BYTERANGE:1316@-1",
        "#EXT-X-BYTERANGE:1316@junk",
        "#EXT-X-BYTERANGE:junk",
    ])
    func rejectsInvalidRanges(_ line: String) {
        #expect(TabloClient.parseByteRange(line) == nil)
    }

    @Test func proxyAcceptsAWellFormedSegmentRequest() throws {
        let source = "http://192.0.2.10/stream/segw.ts?abc"
            .addingPercentEncoding(withAllowedCharacters: .alphanumerics)!
        let seg = try #require(LivePlaylistProxy.parseSeg("/seg?s=\(source)&o=2048&l=1316"))
        #expect(seg.source.absoluteString == "http://192.0.2.10/stream/segw.ts?abc")
        #expect(seg.offset == 2048)
        #expect(seg.length == 1316)
    }

    @Test(arguments: [
        "o=9223372036854775807&l=2",
        "o=0&l=9223372036854775807",
        "o=-1&l=2",
        "o=0&l=0",
    ])
    func proxyRejectsOutOfBoundsSegmentRequests(_ range: String) {
        #expect(LivePlaylistProxy.parseSeg("/seg?s=http%3A%2F%2F192.0.2.10%2Fx&\(range)") == nil)
    }
}
