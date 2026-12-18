import Foundation

/// The servers a Mac can run models with. Frames carry these as plain strings, so a viewer that doesn't know a
/// newer server still reads the rest of the frame.
public enum ModelServer: String, Equatable, Sendable, CaseIterable {
    case ollama, omlx

    public var displayName: String {
        switch self {
        case .ollama: return "Ollama"
        case .omlx: return "oMLX"
        }
    }

    /// The name for a server named in a frame. Nil is Ollama, since frames from before oMLX don't say.
    public static func displayName(for id: String?) -> String {
        guard let id else { return ModelServer.ollama.displayName }
        return ModelServer(rawValue: id)?.displayName ?? id
    }

    /// "Ollama", or "Ollama and oMLX", for a sentence.
    public static func sentenceList(_ ids: [String]?) -> String {
        let names = (ids ?? [ModelServer.ollama.rawValue]).map { displayName(for: $0) }
        guard let last = names.last else { return ModelServer.ollama.displayName }
        return names.count == 1 ? last : names.dropLast().joined(separator: ", ") + " and " + last
    }
}

/// Picks the server whose numbers a Mac shows when it runs more than one: the one doing the most, staying put on a tie.
public enum ServerFocus {
    public struct Candidate: Equatable, Sendable {
        public var server: ModelServer
        public var phase: Phase
        public var hasModels: Bool

        public init(server: ModelServer, phase: Phase, hasModels: Bool) {
            self.server = server
            self.phase = phase
            self.hasModels = hasModels
        }

        var weight: Int {
            switch phase {
            case .generating: return 5
            case .prefill: return 4
            case .loading: return 3
            case .idle: return hasModels ? 2 : 1
            case .offline: return 0
            }
        }
    }

    public static func choose(current: ModelServer, among candidates: [Candidate]) -> ModelServer {
        let currentWeight = candidates.first { $0.server == current }?.weight ?? -1
        var best: Candidate?
        for candidate in candidates where candidate.weight > (best?.weight ?? currentWeight) {
            best = candidate
        }
        return best?.server ?? current
    }
}

/// Where oMLX listens and the key its admin API asks for, from oMLX's own settings.json.
public struct OMLXSettings: Equatable, Sendable {
    public static let defaultPort = 8000

    public var host: String
    public var port: Int
    public var apiKey: String?

    public init(host: String = "127.0.0.1", port: Int = OMLXSettings.defaultPort, apiKey: String? = nil) {
        self.host = host
        self.port = port
        self.apiKey = apiKey
    }

    public var baseURL: URL? {
        let host = self.host.contains(":") ? "[\(self.host)]" : self.host
        return URL(string: "http://\(host):\(port)")
    }

    public static func parse(_ data: Data) -> OMLXSettings? {
        guard let root = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else { return nil }
        let server = root["server"] as? [String: Any] ?? [:]
        let auth = root["auth"] as? [String: Any] ?? [:]
        let key = (auth["api_key"] as? String).flatMap { $0.isEmpty ? nil : $0 }
        return OMLXSettings(
            host: connectHost(forBind: server["host"] as? String),
            port: (server["port"] as? NSNumber)?.intValue ?? defaultPort,
            apiKey: key)
    }

    /// A server bound to every address is reached on loopback. One bound to a single address is reached there.
    static func connectHost(forBind bind: String?) -> String {
        switch bind ?? "" {
        case "", "0.0.0.0", "localhost", "127.0.0.1": return "127.0.0.1"
        case "::", "::1": return "::1"
        case let address: return address
        }
    }

    /// oMLX's data folder, found the way oMLX finds it: `OMLX_BASE_PATH`, then the folder its Mac app
    /// recorded, then `~/.omlx`.
    public static func baseDirectory(environment: [String: String], home: URL, recorded: String?) -> URL {
        if let path = environment["OMLX_BASE_PATH"], !path.isEmpty {
            return URL(fileURLWithPath: NSString(string: path).expandingTildeInPath)
        }
        if let path = recorded?.trimmingCharacters(in: .whitespacesAndNewlines), !path.isEmpty {
            return URL(fileURLWithPath: NSString(string: path).expandingTildeInPath)
        }
        return home.appendingPathComponent(".omlx")
    }

    /// The file oMLX's Mac app writes when its data folder moves.
    public static func recordedBaseFile(home: URL) -> URL {
        home.appendingPathComponent("Library/Application Support/oMLX/base-path")
    }
}

/// What oMLX's admin activity endpoint says each loaded model is doing. It's the feed oMLX's own dashboard polls.
public struct OMLXActivity: Equatable, Sendable {
    public struct Waiting: Equatable, Sendable {
        public var id: String
        public var elapsed: Double
        public var promptTokens: Int?
    }

    /// `total` is the part of the prompt that isn't cached, and `processed` counts within it.
    public struct Prefill: Equatable, Sendable {
        public var id: String
        public var processed: Int
        public var total: Int
        public var speed: Double?
        public var eta: Double?
        public var elapsed: Double?
        public var promptTokens: Int?
        public var cachedTokens: Int?
    }

    public struct Generation: Equatable, Sendable {
        public var id: String
        public var elapsed: Double?
        public var generatedTokens: Int
        public var tokensPerSecond: Double?
        public var promptTokens: Int?
    }

    public struct Model: Equatable, Sendable {
        public var id: String
        public var size: UInt64
        public var isLoading: Bool
        public var waiting: [Waiting]
        public var prefilling: [Prefill]
        public var generating: [Generation]
        public var idleSeconds: Double?
        public var ttlRemaining: Double?

        /// oMLX lists a request only once it has read the first chunk of its prompt, but it reports the model as
        /// idle for exactly 0 seconds from the moment the request takes it.
        public var isStarting: Bool {
            !isLoading && waiting.isEmpty && prefilling.isEmpty && generating.isEmpty && idleSeconds == 0
        }

        public var hasRequests: Bool { !waiting.isEmpty || !prefilling.isEmpty || !generating.isEmpty }
    }

    public var models: [Model]
    /// "ok", "soft" or "hard", from oMLX's memory enforcer.
    public var memoryPressure: String?

    public init(models: [Model] = [], memoryPressure: String? = nil) {
        self.models = models
        self.memoryPressure = memoryPressure
    }
}

/// oMLX's running totals since it started. A request adds to them when it finishes, so the change across one
/// request is that request's exact token counts.
public struct OMLXTotals: Equatable, Sendable {
    public var requests: Int
    public var promptTokens: Int
    public var completionTokens: Int
    public var cachedTokens: Int
    public var version: String?

    public init(requests: Int, promptTokens: Int, completionTokens: Int, cachedTokens: Int, version: String? = nil) {
        self.requests = requests
        self.promptTokens = promptTokens
        self.completionTokens = completionTokens
        self.cachedTokens = cachedTokens
        self.version = version
    }
}

/// Decodes the fields the meter uses from oMLX's admin and OpenAI-style endpoints.
public enum OMLXJSON {
    /// `GET /admin/api/activity`.
    public static func activity(from data: Data) -> OMLXActivity? {
        guard let root = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
            let active = root["active_models"] as? [String: Any],
            let objects = active["models"] as? [[String: Any]]
        else { return nil }
        let pressure = (active["memory_pressure"] as? [String: Any])?["pressure_level"] as? String
        return OMLXActivity(models: objects.compactMap(model), memoryPressure: pressure)
    }

    private static func model(_ object: [String: Any]) -> OMLXActivity.Model? {
        guard let id = object["id"] as? String else { return nil }
        let actual = int(object["actual_size"]) ?? 0
        return OMLXActivity.Model(
            id: id,
            size: UInt64(max(actual > 0 ? actual : int(object["estimated_size"]) ?? 0, 0)),
            isLoading: object["is_loading"] as? Bool ?? false,
            waiting: rows(object["waiting"]).compactMap { row in
                guard let id = row["request_id"] as? String else { return nil }
                return OMLXActivity.Waiting(
                    id: id, elapsed: double(row["elapsed_seconds"]) ?? 0, promptTokens: int(row["prompt_tokens"]))
            },
            prefilling: rows(object["prefilling"]).compactMap { row in
                guard let id = row["request_id"] as? String else { return nil }
                return OMLXActivity.Prefill(
                    id: id, processed: int(row["processed"]) ?? 0, total: int(row["total"]) ?? 0,
                    speed: double(row["speed"]), eta: double(row["eta"]), elapsed: double(row["elapsed"]),
                    promptTokens: int(row["prompt_tokens"]), cachedTokens: int(row["cached_tokens"]))
            },
            generating: rows(object["generating"]).compactMap { row in
                guard let id = row["request_id"] as? String else { return nil }
                return OMLXActivity.Generation(
                    id: id, elapsed: double(row["elapsed_seconds"]), generatedTokens: int(row["generated_tokens"]) ?? 0,
                    tokensPerSecond: double(row["tokens_per_second"]), promptTokens: int(row["prompt_tokens"]))
            },
            idleSeconds: double(object["idle_seconds"]),
            ttlRemaining: double(object["ttl_remaining_seconds"]))
    }

    /// `GET /api/status`.
    public static func totals(from data: Data) -> OMLXTotals? {
        guard let root = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
            let requests = int(root["total_requests"])
        else { return nil }
        return OMLXTotals(
            requests: requests, promptTokens: int(root["total_prompt_tokens"]) ?? 0,
            completionTokens: int(root["total_completion_tokens"]) ?? 0,
            cachedTokens: int(root["total_cached_tokens"]) ?? 0, version: root["version"] as? String)
    }

    /// Each model's context length, from `GET /v1/models`.
    public static func contextLengths(from data: Data) -> [String: Int]? {
        guard let root = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
            let objects = root["data"] as? [[String: Any]]
        else { return nil }
        var result: [String: Int] = [:]
        for object in objects {
            if let id = object["id"] as? String, let length = int(object["max_model_len"]), length > 0 {
                result[id] = length
            }
        }
        return result
    }

    /// The process ID from `GET /health`, which needs no key.
    public static func processID(from data: Data) -> Int32? {
        guard let root = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
            let pid = int(root["pid"]), pid > 0
        else { return nil }
        return Int32(clamping: pid)
    }

    private static func rows(_ value: Any?) -> [[String: Any]] {
        value as? [[String: Any]] ?? []
    }

    private static func int(_ value: Any?) -> Int? {
        (value as? NSNumber)?.intValue
    }

    private static func double(_ value: Any?) -> Double? {
        guard let number = value as? NSNumber, number.doubleValue.isFinite else { return nil }
        return number.doubleValue
    }
}

/// Follows oMLX's requests from one activity reading to the next and turns the ones that finish into completed
/// requests. Token counts come exactly from oMLX's totals. Times are as exact as the readings are frequent: where
/// a request began between two readings, it's taken to have begun halfway between them.
public struct OMLXTracker: Sendable {
    public static let recentLimit = 40
    /// A model that reports a request it never lists is treated as idle after this, in case the report is stuck.
    public static let startingLimit: TimeInterval = 120

    public private(set) var activity: OMLXActivity?
    public private(set) var recent: [CompletedRequest] = []
    public private(set) var stats = SessionStats()
    /// When a request was last seen, for polling quickly through an agent's bursts.
    public private(set) var lastActiveAt: Date?

    private struct Observed: Sendable {
        var task: Int
        var model: String
        var startedAt: Date
        var promptTokens: Int?
        var cachedTokens: Int?
        var generationStartedAt: Date?
        var generatedTokens = 0
        var tokensPerSecond: Double?
        var lastSeen: Date
        /// False for a request already under way when oMLX was first read, whose start can't be told.
        var timed: Bool
    }

    private var inFlight: [String: Observed] = [:]
    private var finished: [Observed] = []
    private var totals: OMLXTotals?
    private var lastReading: Date?
    private var startingSince: Date?
    /// False when the model was already starting at the first reading, so `startingSince` is only a bound.
    private var startingTimed = true
    private var startingTask: Int?
    private var nextTask = 1
    private var nextSequence = 0
    private var loading: Set<String> = []
    private var statsModel: String?
    private var lastContext: (model: String, used: Int)?

    public init(startedAt: Date = Date()) {
        stats.since = startedAt
    }

    /// True until a first set of totals has been read, which later requests are measured against.
    public var needsTotals: Bool { totals == nil }

    /// Takes a new reading. Returns true when requests finished, which `settle(totals:at:)` then records.
    public mutating func update(_ reading: OMLXActivity, at now: Date) -> Bool {
        let previous = lastReading
        lastReading = now
        activity = reading

        // As with Ollama, a model that has just loaded starts its statistics afresh.
        let loadingNow = Set(reading.models.filter(\.isLoading).map(\.id))
        let loaded = loading.subtracting(loadingNow).filter { id in reading.models.contains { $0.id == id } }
        if !loaded.isEmpty { resetStats(at: now) }
        loading = loadingNow

        // Where a request began between readings, halfway between them is the best guess.
        func begunBefore(_ bound: Date) -> Date {
            if let startingSince { return min(startingSince, bound) }
            guard let previous, previous < bound else { return bound }
            return previous.addingTimeInterval(bound.timeIntervalSince(previous) / 2)
        }
        // Without an earlier reading, a request first seen under way may have begun at any time before it.
        func startIsKnown() -> Bool { startingSince != nil ? startingTimed : previous != nil }

        var seen = Set<String>()
        for model in reading.models {
            for row in model.waiting {
                seen.insert(row.id)
                // A queued request says exactly when it arrived.
                let arrival = now.addingTimeInterval(-row.elapsed)
                observe(row.id, model: model.id, startedAt: arrival, timed: true, exactStart: true, at: now) {
                    if $0.promptTokens == nil { $0.promptTokens = row.promptTokens }
                }
            }
            for row in model.prefilling {
                seen.insert(row.id)
                // The prefill clock starts after the first chunk, so the request began before it.
                let listed = now.addingTimeInterval(-(row.elapsed ?? 0))
                observe(row.id, model: model.id, startedAt: begunBefore(listed), timed: startIsKnown(), at: now) {
                    $0.promptTokens = row.promptTokens ?? ($0.promptTokens ?? (row.cachedTokens ?? 0) + row.total)
                    if let cached = row.cachedTokens { $0.cachedTokens = cached }
                }
            }
            for row in model.generating {
                seen.insert(row.id)
                let generationStart = now.addingTimeInterval(-(row.elapsed ?? 0))
                observe(
                    row.id, model: model.id, startedAt: begunBefore(generationStart), timed: startIsKnown(), at: now
                ) {
                    if $0.generationStartedAt == nil { $0.generationStartedAt = min(generationStart, now) }
                    if let prompt = row.promptTokens, prompt > 0 { $0.promptTokens = prompt }
                    $0.generatedTokens = max($0.generatedTokens, row.generatedTokens)
                    if let rate = row.tokensPerSecond, rate > 0 { $0.tokensPerSecond = rate }
                }
            }
        }

        if reading.models.contains(where: \.isStarting) {
            if startingSince == nil {
                startingSince = previous.map { $0.addingTimeInterval(now.timeIntervalSince($0) / 2) } ?? now
                startingTimed = previous != nil
            }
            if startingTask == nil {
                startingTask = nextTask
                nextTask += 1
            }
        } else {
            startingSince = nil
            startingTask = nil
        }
        if !seen.isEmpty || startingSince != nil { lastActiveAt = now }

        for (id, request) in inFlight where !seen.contains(id) {
            inFlight[id] = nil
            finished.append(request)
        }
        return !finished.isEmpty
    }

    private mutating func observe(
        _ id: String, model: String, startedAt: Date, timed: Bool, exactStart: Bool = false, at now: Date,
        _ change: (inout Observed) -> Void
    ) {
        var request: Observed
        if let existing = inFlight[id] {
            request = existing
        } else {
            // The request that was starting unlisted is this one, so it keeps its number and start.
            let task = startingTask ?? nextTask
            if startingTask == nil { nextTask += 1 }
            startingTask = nil
            startingSince = nil
            request = Observed(task: task, model: model, startedAt: startedAt, lastSeen: now, timed: timed)
        }
        // Later readings only bound the start of a request first seen under way, but an arrival time is exact.
        if exactStart { request.timed = true }
        request.startedAt = min(request.startedAt, startedAt)
        request.lastSeen = now
        change(&request)
        inFlight[id] = request
    }

    /// Records the requests that finished, with exact counts from oMLX's totals where they can be told apart.
    /// Pass nil when the totals couldn't be read, and the counts seen in the readings are used instead.
    public mutating func settle(totals new: OMLXTotals?, at now: Date) {
        defer {
            finished.removeAll()
            if let new { totals = new }
        }
        guard !finished.isEmpty else { return }
        var exact: OMLXTotals?
        if let new, let old = totals {
            let delta = OMLXTotals(
                requests: new.requests - old.requests, promptTokens: new.promptTokens - old.promptTokens,
                completionTokens: new.completionTokens - old.completionTokens,
                cachedTokens: new.cachedTokens - old.cachedTokens)
            // Totals that went down mean oMLX restarted, and requests it didn't count were cancelled.
            guard delta.requests > 0, delta.promptTokens >= 0, delta.completionTokens >= 0, delta.cachedTokens >= 0
            else { return }
            if delta.requests == 1, finished.count == 1 { exact = delta }
        }
        for request in finished.sorted(by: { $0.startedAt < $1.startedAt }) {
            record(request, exact: exact, at: now)
        }
    }

    private mutating func record(_ request: Observed, exact: OMLXTotals?, at now: Date) {
        // Without a start, the time to first token would be a guess, and it would throw off the statistics.
        guard request.timed, let generationStart = request.generationStartedAt else { return }
        if request.model != statsModel {
            if statsModel != nil { resetStats(at: now) }
            statsModel = request.model
        }
        let prompt = max(exact?.promptTokens ?? request.promptTokens ?? 0, 0)
        let cached = min(max(exact?.cachedTokens ?? request.cachedTokens ?? 0, 0), prompt)
        let generated = max(exact?.completionTokens ?? request.generatedTokens, 0)

        // It ended after the last reading that showed it, by about the time its remaining tokens took.
        var end = request.lastSeen
        if generated > request.generatedTokens, let rate = request.tokensPerSecond, rate > 0 {
            end = end.addingTimeInterval(Double(generated - request.generatedTokens) / rate)
        }
        end = max(min(end, now), generationStart)

        let promptMilliseconds = max(generationStart.timeIntervalSince(request.startedAt), 0) * 1000
        let generationMilliseconds = end.timeIntervalSince(generationStart) * 1000
        let evaluated = prompt - cached
        let completed = CompletedRequest(
            sequence: nextSequence, task: request.task, finishedAt: end, promptTokens: prompt,
            evaluatedTokens: evaluated, promptMilliseconds: promptMilliseconds,
            promptTPS: promptMilliseconds > 0 ? Double(evaluated) * 1000 / promptMilliseconds : 0,
            generatedTokens: generated, generationMilliseconds: generationMilliseconds,
            generationTPS: generationMilliseconds > 0 ? Double(generated) * 1000 / generationMilliseconds : 0)
        nextSequence += 1
        recent.insert(completed, at: 0)
        if recent.count > Self.recentLimit { recent.removeLast(recent.count - Self.recentLimit) }
        stats.record(completed)
        lastContext = (request.model, prompt + generated)
    }

    private mutating func resetStats(at now: Date) {
        recent.removeAll()
        stats = SessionStats()
        stats.since = now
        statsModel = nil
        lastContext = nil
    }

    /// oMLX went away. Requests in flight are dropped, since there's no telling how they ended.
    public mutating func disconnect() {
        activity = nil
        inFlight.removeAll()
        finished.removeAll()
        startingSince = nil
        startingTask = nil
        lastReading = nil
        // A restarted oMLX counts from zero, so the old totals mean nothing.
        totals = nil
    }

    public func snapshot(at now: Date, contextLengths: [String: Int]) -> LiveSnapshot {
        var snapshot = LiveSnapshot()
        guard let activity else {
            snapshot.phase = .offline
            return snapshot
        }
        for model in activity.models {
            guard let row = model.generating.first else { continue }
            snapshot.phase = .generating
            snapshot.task = inFlight[row.id]?.task
            snapshot.generatedTokens = row.generatedTokens
            snapshot.liveTPS = row.tokensPerSecond.flatMap { $0 > 0 ? $0 : nil }
            snapshot.phaseElapsed = row.elapsed
            snapshot.contextSize = contextLengths[model.id]
            snapshot.contextUsed = (row.promptTokens ?? inFlight[row.id]?.promptTokens ?? 0) + row.generatedTokens
            return snapshot
        }
        for model in activity.models {
            guard let row = model.prefilling.first else { continue }
            let cached = row.cachedTokens ?? 0
            let done = min(max(row.processed, 0), row.total)
            let prompt = row.promptTokens ?? cached + row.total
            snapshot.phase = .prefill
            snapshot.task = inFlight[row.id]?.task
            snapshot.promptTokens = prompt
            snapshot.promptCached = cached
            snapshot.promptDone = done
            snapshot.promptToProcess = row.total
            // The same definition as Ollama's: the cached prefix counts as read.
            if prompt > 0 { snapshot.promptFraction = min(Double(cached + done) / Double(prompt), 1) }
            snapshot.promptTPS = row.speed.flatMap { $0 > 0 ? $0 : nil }
            snapshot.etaSeconds = snapshot.promptTPS == nil ? nil : row.eta
            snapshot.phaseElapsed = row.elapsed
            snapshot.contextSize = contextLengths[model.id]
            snapshot.contextUsed = cached + done
            return snapshot
        }
        if let waiting = activity.models.lazy.compactMap(\.waiting.first).first {
            snapshot.phase = .prefill
            snapshot.task = inFlight[waiting.id]?.task
            return snapshot
        }
        if let startingSince, now.timeIntervalSince(startingSince) < Self.startingLimit {
            snapshot.phase = .prefill
            snapshot.task = startingTask
            return snapshot
        }
        if activity.models.contains(where: \.isLoading) {
            snapshot.phase = .loading
            return snapshot
        }
        snapshot.phase = .idle
        if let lastContext, activity.models.contains(where: { $0.id == lastContext.model }) {
            snapshot.contextUsed = lastContext.used
            snapshot.contextSize = contextLengths[lastContext.model]
        }
        return snapshot
    }

    /// The model the window is about: the one a request is using, in the same order `snapshot` looks, or else
    /// the one used last.
    public func activeModel(at now: Date) -> String? {
        guard let models = activity?.models else { return nil }
        if let busy = models.first(where: { !$0.generating.isEmpty })
            ?? models.first(where: { !$0.prefilling.isEmpty }) ?? models.first(where: { !$0.waiting.isEmpty })
        {
            return busy.id
        }
        if let startingSince, now.timeIntervalSince(startingSince) < Self.startingLimit,
            let starting = models.first(where: \.isStarting)
        {
            return starting.id
        }
        return models.filter { !$0.isLoading }.min { ($0.idleSeconds ?? .infinity) < ($1.idleSeconds ?? .infinity) }?.id
    }

    /// The loaded models, as the window lists them: the one in use first, since the header names the first, then
    /// the rest from the most recently used. oMLX itself lists them in the order they loaded.
    /// oMLX models live in unified memory, so all of each is on the GPU.
    public func loadedModels(at now: Date, contextLengths: [String: Int]) -> [LoadedModel] {
        let active = activeModel(at: now)
        let loaded = (activity?.models ?? []).filter { !$0.isLoading }.enumerated().sorted { a, b in
            if (a.element.id == active) != (b.element.id == active) { return a.element.id == active }
            let (idleA, idleB) = (a.element.idleSeconds ?? .infinity, b.element.idleSeconds ?? .infinity)
            return idleA != idleB ? idleA < idleB : a.offset < b.offset
        }
        return loaded.map(\.element).map { model in
            LoadedModel(
                name: model.id, size: model.size, sizeVRAM: model.size, contextLength: contextLengths[model.id],
                expiresAt: model.ttlRemaining.map { now.addingTimeInterval($0) }, parameterSize: nil,
                quantization: nil, server: ModelServer.omlx.rawValue)
        }
    }

    public func notices(at now: Date) -> [Notice] {
        switch activity?.memoryPressure {
        case "soft":
            return [
                Notice(
                    id: "omlx-memory", severity: .warning,
                    text: "oMLX is near its memory limit, so it may unload a model or turn requests away.", at: now)
            ]
        case "hard":
            return [
                Notice(
                    id: "omlx-memory", severity: .serious,
                    text: "oMLX is at its memory limit, so it's unloading models and turning requests away.", at: now)
            ]
        default:
            return []
        }
    }
}
