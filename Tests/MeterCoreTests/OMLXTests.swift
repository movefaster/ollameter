import Foundation
import XCTest

@testable import MeterCore

final class OMLXParsingTests: XCTestCase {
    func testActivity() throws {
        let json = """
            {"active_models": {"models": [{
                "id": "example-model-4bit", "estimated_size": 9000, "actual_size": 8000, "is_loading": false,
                "waiting": [{"request_id": "w1", "queue_position": 1, "elapsed_seconds": 0.5, "prompt_tokens": 300}],
                "prefilling": [{"request_id": "p1", "processed": 545, "total": 562, "speed": 72.4, "eta": 0.1,
                                "elapsed": 0.2, "phase": "prefill", "detail": null, "prompt_tokens": 25138,
                                "cached_tokens": 24576}],
                "generating": [{"request_id": "g1", "elapsed_seconds": 1.15, "generated_tokens": 52,
                                "tokens_per_second": 45.1, "last_activity_age_seconds": 0.02, "prompt_tokens": 25149,
                                "max_tokens": null}],
                "idle_seconds": 0.0, "ttl_remaining_seconds": null}],
              "memory_pressure": {"pressure_level": "soft"}}}
            """
        let activity = try XCTUnwrap(OMLXJSON.activity(from: Data(json.utf8)))
        XCTAssertEqual(activity.memoryPressure, "soft")
        let model = try XCTUnwrap(activity.models.first)
        XCTAssertEqual(model.id, "example-model-4bit")
        XCTAssertEqual(model.size, 8000)
        XCTAssertEqual(model.waiting, [OMLXActivity.Waiting(id: "w1", elapsed: 0.5, promptTokens: 300)])
        XCTAssertEqual(
            model.prefilling,
            [
                OMLXActivity.Prefill(
                    id: "p1", processed: 545, total: 562, speed: 72.4, eta: 0.1, elapsed: 0.2, promptTokens: 25138,
                    cachedTokens: 24576)
            ])
        XCTAssertEqual(
            model.generating,
            [
                OMLXActivity.Generation(
                    id: "g1", elapsed: 1.15, generatedTokens: 52, tokensPerSecond: 45.1, promptTokens: 25149)
            ])
        XCTAssertEqual(model.idleSeconds, 0)
        XCTAssertNil(model.ttlRemaining)
        XCTAssertFalse(model.isStarting, "requests are listed, so it isn't waiting on an unlisted one")
    }

    func testEstimatedSizeStandsInBeforeTheModelIsMeasured() throws {
        let json = #"{"active_models": {"models": [{"id": "m", "estimated_size": 9000, "actual_size": 0}]}}"#
        XCTAssertEqual(try XCTUnwrap(OMLXJSON.activity(from: Data(json.utf8))).models.first?.size, 9000)
    }

    func testRejectsOtherBodies() {
        XCTAssertNil(OMLXJSON.activity(from: Data(#"{"detail": "Admin authentication required"}"#.utf8)))
        XCTAssertNil(OMLXJSON.totals(from: Data("not json".utf8)))
    }

    func testTotalsContextLengthsAndProcess() throws {
        let status = #"{"status": "ok", "version": "0.8.5", "total_requests": 447, "total_prompt_tokens": 34110252,"#
            + #" "total_completion_tokens": 185715, "total_cached_tokens": 33232343, "active_requests": 0}"#
        XCTAssertEqual(
            OMLXJSON.totals(from: Data(status.utf8)),
            OMLXTotals(
                requests: 447, promptTokens: 34_110_252, completionTokens: 185_715, cachedTokens: 33_232_343,
                version: "0.8.5"))
        let models = #"{"object": "list", "data": [{"id": "a", "max_model_len": 131072}, {"id": "b"}]}"#
        XCTAssertEqual(OMLXJSON.contextLengths(from: Data(models.utf8)), ["a": 131_072])
        XCTAssertEqual(OMLXJSON.processID(from: Data(#"{"status": "healthy", "pid": 4321}"#.utf8)), 4321)
    }

    func testSettings() throws {
        let json = #"{"server": {"host": "0.0.0.0", "port": 8123}, "auth": {"api_key": "secret"}}"#
        let settings = try XCTUnwrap(OMLXSettings.parse(Data(json.utf8)))
        XCTAssertEqual(settings, OMLXSettings(host: "127.0.0.1", port: 8123, apiKey: "secret"))
        XCTAssertEqual(settings.baseURL?.absoluteString, "http://127.0.0.1:8123")

        let unset = try XCTUnwrap(OMLXSettings.parse(Data(#"{"auth": {"api_key": ""}}"#.utf8)))
        XCTAssertEqual(unset, OMLXSettings(host: "127.0.0.1", port: 8000, apiKey: nil))

        let ipv6 = try XCTUnwrap(OMLXSettings.parse(Data(#"{"server": {"host": "::"}}"#.utf8)))
        XCTAssertEqual(ipv6.baseURL?.absoluteString, "http://[::1]:8000")
        let single = try XCTUnwrap(OMLXSettings.parse(Data(#"{"server": {"host": "10.0.0.5"}}"#.utf8)))
        XCTAssertEqual(single.host, "10.0.0.5")
    }

    func testDataFolderIsFoundTheWayOMLXFindsIt() {
        let home = URL(fileURLWithPath: "/Users/someone")
        XCTAssertEqual(
            OMLXSettings.baseDirectory(environment: [:], home: home, recorded: nil).path, "/Users/someone/.omlx")
        XCTAssertEqual(
            OMLXSettings.baseDirectory(environment: [:], home: home, recorded: "/Volumes/Data/omlx\n").path,
            "/Volumes/Data/omlx")
        XCTAssertEqual(
            OMLXSettings.baseDirectory(
                environment: ["OMLX_BASE_PATH": "/opt/omlx"], home: home, recorded: "/Volumes/Data/omlx"
            ).path,
            "/opt/omlx")
    }
}

final class OMLXTrackerTests: XCTestCase {
    private let t0 = Date(timeIntervalSince1970: 1_800_000_000)
    private let lengths = ["m": 131_072]
    private let baseline = OMLXTotals(requests: 10, promptTokens: 1_000, completionTokens: 100, cachedTokens: 500)

    private func at(_ seconds: Double) -> Date { t0.addingTimeInterval(seconds) }

    private func model(
        idle: Double? = 30, loading: Bool = false, waiting: [OMLXActivity.Waiting] = [],
        prefilling: [OMLXActivity.Prefill] = [], generating: [OMLXActivity.Generation] = []
    ) -> OMLXActivity {
        OMLXActivity(models: [
            OMLXActivity.Model(
                id: "m", size: 8_000, isLoading: loading, waiting: waiting, prefilling: prefilling,
                generating: generating, idleSeconds: idle, ttlRemaining: nil)
        ])
    }

    private func prefill(_ processed: Int, speed: Double?, elapsed: Double, id: String = "a") -> OMLXActivity {
        model(idle: 0, prefilling: [
            OMLXActivity.Prefill(
                id: id, processed: processed, total: 10_000, speed: speed, eta: speed.map { 10_000 / $0 },
                elapsed: elapsed, promptTokens: 12_000, cachedTokens: 2_000)
        ])
    }

    private func generating(_ tokens: Int, elapsed: Double, id: String = "a") -> OMLXActivity {
        model(idle: 0, generating: [
            OMLXActivity.Generation(id: id, elapsed: elapsed, generatedTokens: tokens, tokensPerSecond: 40, promptTokens: 12_000)
        ])
    }

    private func started() -> OMLXTracker {
        var tracker = OMLXTracker(startedAt: t0)
        XCTAssertFalse(tracker.update(model(), at: at(0)))
        XCTAssertTrue(tracker.needsTotals)
        tracker.settle(totals: baseline, at: at(0))
        XCTAssertFalse(tracker.needsTotals)
        return tracker
    }

    func testFollowsARequestFromStartToFinish() throws {
        var tracker = started()
        XCTAssertEqual(tracker.snapshot(at: at(0), contextLengths: lengths).phase, .idle)

        // Before its first chunk is read, the request shows only as a model idle for 0 seconds.
        XCTAssertFalse(tracker.update(model(idle: 0), at: at(1)))
        let starting = tracker.snapshot(at: at(1), contextLengths: lengths)
        XCTAssertEqual(starting.phase, .prefill)
        XCTAssertNil(starting.promptFraction)

        XCTAssertFalse(tracker.update(prefill(4_096, speed: 0, elapsed: 0), at: at(2)))
        var snapshot = tracker.snapshot(at: at(2), contextLengths: lengths)
        XCTAssertEqual(snapshot.phase, .prefill)
        XCTAssertEqual(snapshot.task, starting.task, "it's the request that was starting")
        XCTAssertEqual(snapshot.promptTokens, 12_000)
        XCTAssertEqual(snapshot.promptCached, 2_000)
        XCTAssertEqual(snapshot.promptDone, 4_096)
        XCTAssertEqual(snapshot.promptToProcess, 10_000)
        XCTAssertEqual(try XCTUnwrap(snapshot.promptFraction), Double(2_000 + 4_096) / 12_000, accuracy: 1e-9)
        XCTAssertNil(snapshot.promptTPS, "a speed of 0 means none measured yet")
        XCTAssertNil(snapshot.etaSeconds)
        XCTAssertEqual(snapshot.contextSize, 131_072)

        XCTAssertFalse(tracker.update(prefill(8_192, speed: 700, elapsed: 6), at: at(8)))
        snapshot = tracker.snapshot(at: at(8), contextLengths: lengths)
        XCTAssertEqual(snapshot.promptTPS, 700)
        XCTAssertEqual(try XCTUnwrap(snapshot.etaSeconds), 10_000 / 700, accuracy: 1e-9)

        XCTAssertFalse(tracker.update(generating(20, elapsed: 0.5), at: at(11)))
        snapshot = tracker.snapshot(at: at(11), contextLengths: lengths)
        XCTAssertEqual(snapshot.phase, .generating)
        XCTAssertEqual(snapshot.generatedTokens, 20)
        XCTAssertEqual(snapshot.liveTPS, 40)
        XCTAssertEqual(snapshot.contextUsed, 12_020)
        XCTAssertFalse(tracker.update(generating(100, elapsed: 2.5), at: at(13)))

        // Gone from the list: it finished, and oMLX's totals say exactly what it used.
        XCTAssertTrue(tracker.update(model(idle: 0.4), at: at(14)))
        tracker.settle(
            totals: OMLXTotals(requests: 11, promptTokens: 13_000, completionTokens: 210, cachedTokens: 2_500),
            at: at(14))

        let request = try XCTUnwrap(tracker.recent.first)
        XCTAssertEqual(tracker.recent.count, 1)
        XCTAssertEqual(request.promptTokens, 12_000)
        XCTAssertEqual(request.cachedTokens, 2_000)
        XCTAssertEqual(request.evaluatedTokens, 10_000)
        XCTAssertEqual(request.generatedTokens, 110)
        // It began halfway between the last idle reading and the first busy one, and generated from 10.5 s.
        XCTAssertEqual(request.promptMilliseconds, 10_000, accuracy: 1)
        XCTAssertEqual(request.promptTPS, 1_000, accuracy: 0.1)
        // The last 10 tokens at 40 t/s took a quarter second after the last reading.
        XCTAssertEqual(request.generationMilliseconds, 2_750, accuracy: 1)
        XCTAssertEqual(request.generationTPS, 40, accuracy: 0.01)
        XCTAssertEqual(request.finishedAt, at(13.25))
        XCTAssertEqual(tracker.stats.requests, 1)
        XCTAssertEqual(tracker.stats.since, t0)

        snapshot = tracker.snapshot(at: at(14), contextLengths: lengths)
        XCTAssertEqual(snapshot.phase, .idle)
        XCTAssertEqual(snapshot.contextUsed, 12_110)
        XCTAssertEqual(snapshot.contextSize, 131_072)
    }

    func testACancelledRequestIsNotRecorded() {
        var tracker = started()
        _ = tracker.update(generating(20, elapsed: 0.5), at: at(1))
        XCTAssertTrue(tracker.update(model(), at: at(2)))
        tracker.settle(totals: baseline, at: at(2))
        XCTAssertTrue(tracker.recent.isEmpty)
    }

    func testARestartedServerIsNotMistakenForRequests() {
        var tracker = started()
        _ = tracker.update(generating(20, elapsed: 0.5), at: at(1))
        XCTAssertTrue(tracker.update(model(), at: at(2)))
        tracker.settle(totals: OMLXTotals(requests: 1, promptTokens: 50, completionTokens: 5, cachedTokens: 0), at: at(2))
        XCTAssertTrue(tracker.recent.isEmpty)
    }

    func testRequestsThatFinishTogetherKeepWhatWasSeen() {
        var tracker = started()
        let both = OMLXActivity(models: [
            OMLXActivity.Model(
                id: "m", size: 8_000, isLoading: false, waiting: [], prefilling: [],
                generating: [
                    OMLXActivity.Generation(id: "a", elapsed: 1, generatedTokens: 30, tokensPerSecond: 30, promptTokens: 500),
                    OMLXActivity.Generation(id: "b", elapsed: 1, generatedTokens: 40, tokensPerSecond: 40, promptTokens: 700),
                ], idleSeconds: 0, ttlRemaining: nil)
        ])
        _ = tracker.update(both, at: at(1))
        XCTAssertTrue(tracker.update(model(), at: at(2)))
        tracker.settle(
            totals: OMLXTotals(requests: 12, promptTokens: 2_200, completionTokens: 180, cachedTokens: 500), at: at(2))
        XCTAssertEqual(tracker.recent.map(\.generatedTokens).sorted(), [30, 40])
        XCTAssertEqual(tracker.recent.map(\.promptTokens).sorted(), [500, 700])
    }

    func testAQueuedRequestKeepsItsArrivalTime() throws {
        var tracker = started()
        let queued = model(idle: 0, waiting: [OMLXActivity.Waiting(id: "a", elapsed: 0.3, promptTokens: 12_000)])
        _ = tracker.update(queued, at: at(5))
        XCTAssertEqual(tracker.snapshot(at: at(5), contextLengths: lengths).phase, .prefill)
        // oMLX lists it as waiting and reading at once for a moment.
        var both = prefill(9_000, speed: 900, elapsed: 1)
        both.models[0].waiting = [OMLXActivity.Waiting(id: "a", elapsed: 1.3, promptTokens: 12_000)]
        _ = tracker.update(both, at: at(6))
        _ = tracker.update(generating(10, elapsed: 0.2), at: at(7))
        XCTAssertTrue(tracker.update(model(), at: at(8)))
        tracker.settle(
            totals: OMLXTotals(requests: 11, promptTokens: 13_000, completionTokens: 110, cachedTokens: 2_500), at: at(8))
        let request = try XCTUnwrap(tracker.recent.first)
        XCTAssertEqual(tracker.recent.count, 1)
        XCTAssertEqual(request.promptMilliseconds, (6.8 - 4.7) * 1000, accuracy: 1)
    }

    func testAModelStuckStartingIsEventuallyIdle() {
        var tracker = started()
        _ = tracker.update(model(idle: 0), at: at(1))
        XCTAssertEqual(tracker.snapshot(at: at(60), contextLengths: lengths).phase, .prefill)
        _ = tracker.update(model(idle: 0), at: at(200))
        XCTAssertEqual(tracker.snapshot(at: at(200), contextLengths: lengths).phase, .idle)
    }

    func testLoadingAndThenStartingAfresh() throws {
        var tracker = started()
        _ = tracker.update(generating(20, elapsed: 0.5), at: at(1))
        _ = tracker.update(model(), at: at(2))
        tracker.settle(
            totals: OMLXTotals(requests: 11, promptTokens: 13_000, completionTokens: 120, cachedTokens: 500), at: at(2))
        XCTAssertEqual(tracker.stats.requests, 1)

        _ = tracker.update(model(idle: nil, loading: true), at: at(3))
        XCTAssertEqual(tracker.snapshot(at: at(3), contextLengths: lengths).phase, .loading)
        XCTAssertTrue(tracker.loadedModels(at: at(3), contextLengths: lengths).isEmpty)

        _ = tracker.update(model(), at: at(30))
        XCTAssertEqual(tracker.stats.requests, 0, "statistics follow the loaded model")
        XCTAssertEqual(tracker.stats.since, at(30))
        let loaded = try XCTUnwrap(tracker.loadedModels(at: at(30), contextLengths: lengths).first)
        XCTAssertEqual(loaded.server, "omlx")
        XCTAssertEqual(loaded.contextLength, 131_072)
        XCTAssertEqual(loaded.sizeVRAM, loaded.size, "unified memory is all the GPU's")
    }

    func testListsTheModelInUseFirst() {
        func two(firstIdle: Double, second: OMLXActivity.Model) -> OMLXActivity {
            OMLXActivity(models: [
                OMLXActivity.Model(
                    id: "first", size: 8_000, isLoading: false, waiting: [], prefilling: [], generating: [],
                    idleSeconds: firstIdle, ttlRemaining: nil),
                second,
            ])
        }
        func second(idle: Double, generating: [OMLXActivity.Generation] = []) -> OMLXActivity.Model {
            OMLXActivity.Model(
                id: "second", size: 4_000, isLoading: false, waiting: [], prefilling: [], generating: generating,
                idleSeconds: idle, ttlRemaining: nil)
        }
        func names(_ tracker: OMLXTracker, _ seconds: Double) -> [String] {
            tracker.loadedModels(at: at(seconds), contextLengths: lengths).map(\.name)
        }

        var tracker = started()
        // oMLX lists models in the order they loaded, but the one generating is the one the header names.
        let busy = OMLXActivity.Generation(id: "a", elapsed: 1, generatedTokens: 10, tokensPerSecond: 40, promptTokens: 500)
        _ = tracker.update(two(firstIdle: 600, second: second(idle: 0, generating: [busy])), at: at(1))
        XCTAssertEqual(tracker.activeModel(at: at(1)), "second")
        XCTAssertEqual(names(tracker, 1), ["second", "first"])

        // Once idle, the one used last stays first.
        _ = tracker.update(two(firstIdle: 601, second: second(idle: 0.5)), at: at(2))
        XCTAssertEqual(names(tracker, 2), ["second", "first"])

        // A request on the other model brings it to the front.
        var reading = two(firstIdle: 0, second: second(idle: 3))
        reading.models[0].generating = [
            OMLXActivity.Generation(id: "b", elapsed: 1, generatedTokens: 10, tokensPerSecond: 40, promptTokens: 500)
        ]
        _ = tracker.update(reading, at: at(5))
        XCTAssertEqual(names(tracker, 5), ["first", "second"])

        // While a request waits unlisted, the model it took is the one in use.
        _ = tracker.update(two(firstIdle: 2, second: second(idle: 0)), at: at(8))
        XCTAssertEqual(names(tracker, 8), ["second", "first"])
    }

    func testARequestAlreadyUnderWayIsNotTimed() {
        // The first reading after connecting shows a request that began at some unknown time before it.
        var tracker = OMLXTracker(startedAt: t0)
        tracker.settle(totals: baseline, at: at(0))
        _ = tracker.update(generating(20, elapsed: 0.5), at: at(1))
        _ = tracker.update(generating(60, elapsed: 1.5), at: at(2))
        XCTAssertTrue(tracker.update(model(), at: at(3)))
        tracker.settle(
            totals: OMLXTotals(requests: 11, promptTokens: 13_000, completionTokens: 160, cachedTokens: 500), at: at(3))
        XCTAssertTrue(tracker.recent.isEmpty)
        XCTAssertNil(tracker.stats.firstTokenMin, "a made-up time to first token would skew the statistics")

        // The next one starts between readings, so it's timed as usual.
        _ = tracker.update(generating(20, elapsed: 0.5, id: "b"), at: at(5))
        XCTAssertTrue(tracker.update(model(), at: at(6)))
        tracker.settle(
            totals: OMLXTotals(requests: 12, promptTokens: 26_000, completionTokens: 300, cachedTokens: 1_000), at: at(6))
        XCTAssertEqual(tracker.recent.count, 1)
        XCTAssertEqual(tracker.recent.first?.promptMilliseconds ?? 0, 750, accuracy: 1)
    }

    func testMemoryPressureBecomesANotice() {
        var tracker = started()
        XCTAssertTrue(tracker.notices(at: at(0)).isEmpty)
        var pressed = model()
        pressed.memoryPressure = "hard"
        _ = tracker.update(pressed, at: at(1))
        XCTAssertEqual(tracker.notices(at: at(1)).map(\.severity), [.serious])
    }

    func testDisconnectingForgetsTheServer() {
        var tracker = started()
        _ = tracker.update(generating(20, elapsed: 0.5), at: at(1))
        tracker.disconnect()
        XCTAssertEqual(tracker.snapshot(at: at(2), contextLengths: lengths).phase, .offline)
        XCTAssertTrue(tracker.needsTotals)
    }
}

final class ServerFocusTests: XCTestCase {
    private func candidates(ollama: Phase, _ ollamaModels: Bool, omlx: Phase, _ omlxModels: Bool) -> [ServerFocus.Candidate] {
        [
            ServerFocus.Candidate(server: .ollama, phase: ollama, hasModels: ollamaModels),
            ServerFocus.Candidate(server: .omlx, phase: omlx, hasModels: omlxModels),
        ]
    }

    func testFollowsTheBusierServer() {
        XCTAssertEqual(ServerFocus.choose(current: .ollama, among: candidates(ollama: .idle, true, omlx: .generating, true)), .omlx)
        XCTAssertEqual(ServerFocus.choose(current: .omlx, among: candidates(ollama: .prefill, true, omlx: .idle, true)), .ollama)
    }

    func testStaysPutOnATie() {
        XCTAssertEqual(ServerFocus.choose(current: .omlx, among: candidates(ollama: .idle, true, omlx: .idle, true)), .omlx)
        XCTAssertEqual(ServerFocus.choose(current: .ollama, among: candidates(ollama: .generating, true, omlx: .generating, true)), .ollama)
    }

    func testPrefersAServerThatIsRunningOrHasAModel() {
        XCTAssertEqual(ServerFocus.choose(current: .ollama, among: candidates(ollama: .offline, false, omlx: .idle, false)), .omlx)
        XCTAssertEqual(ServerFocus.choose(current: .omlx, among: candidates(ollama: .idle, true, omlx: .idle, false)), .ollama)
    }

    func testOllamaAloneStaysOllama() {
        let alone = [ServerFocus.Candidate(server: .ollama, phase: .offline, hasModels: false)]
        XCTAssertEqual(ServerFocus.choose(current: .ollama, among: alone), .ollama)
    }

    func testNames() {
        XCTAssertEqual(ModelServer.sentenceList(nil), "Ollama")
        XCTAssertEqual(ModelServer.sentenceList(["ollama", "omlx"]), "Ollama and oMLX")
        XCTAssertEqual(ModelServer.displayName(for: nil), "Ollama")
        XCTAssertEqual(ModelServer.displayName(for: "someday-server"), "someday-server")
    }

    func testSummariesNameTheServerShown() {
        var model = MeterViewModel()
        model.server = "omlx"
        model.servers = ["ollama", "omlx"]
        model.models = [
            LoadedModel(
                name: "m", size: 1, sizeVRAM: 1, contextLength: nil, expiresAt: nil, parameterSize: nil,
                quantization: nil, server: "omlx")
        ]
        var presenter = DisplayPresenter()
        XCTAssertEqual(presenter.present(model).summary, "oMLX is idle with m loaded")
        model.snapshot.phase = .offline
        XCTAssertEqual(presenter.present(model).summary, "Ollama and oMLX aren't running")
    }

    func testFramesCarryTheServer() throws {
        var model = MeterViewModel()
        model.now = Date(timeIntervalSince1970: 1_800_000_000)
        model.server = "omlx"
        model.servers = ["ollama", "omlx"]
        model.stats.since = Date(timeIntervalSince1970: 1_799_990_000)
        model.models = [
            LoadedModel(
                name: "m", size: 1, sizeVRAM: 1, contextLength: nil, expiresAt: nil, parameterSize: nil,
                quantization: nil, server: "omlx")
        ]
        let data = try XCTUnwrap(SharedFrame(host: "studio", app: "0.5.0", model: model).encoded())
        guard case .success(let frame) = SharedFrame.decode(data) else { return XCTFail("didn't decode") }
        XCTAssertEqual(frame.model.server, "omlx")
        XCTAssertEqual(frame.model.servers, ["ollama", "omlx"])
        XCTAssertEqual(frame.model.models.first?.server, "omlx")
        XCTAssertEqual(frame.model.stats.since, model.stats.since)
    }
}
