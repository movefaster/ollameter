import Foundation
import MeterCore

/// Talks to oMLX on this Mac. Its admin API answers from memory in a few milliseconds and, when the key is
/// right, writes nothing to oMLX's log.
final class OMLXClient {
    enum Failure: Error { case unreachable, refused }

    let settings: OMLXSettings
    private let base: URL
    private let session: URLSession

    init?(settings: OMLXSettings) {
        guard let base = settings.baseURL else { return nil }
        self.settings = settings
        self.base = base
        let configuration = URLSessionConfiguration.ephemeral
        configuration.timeoutIntervalForRequest = 2
        configuration.connectionProxyDictionary = [:]
        configuration.requestCachePolicy = .reloadIgnoringLocalCacheData
        session = URLSession(configuration: configuration)
    }

    func activity() async -> Result<OMLXActivity, Failure> {
        switch await fetch("admin/api/activity") {
        case .success(let data):
            return OMLXJSON.activity(from: data).map { .success($0) } ?? .failure(.unreachable)
        case .failure(let failure):
            return .failure(failure)
        }
    }

    func totals() async -> OMLXTotals? {
        (try? await fetch("api/status").get()).flatMap(OMLXJSON.totals)
    }

    func contextLengths() async -> [String: Int]? {
        (try? await fetch("v1/models").get()).flatMap(OMLXJSON.contextLengths)
    }

    func processID() async -> pid_t? {
        (try? await fetch("health").get()).flatMap(OMLXJSON.processID)
    }

    /// oMLX aborts a model's requests before unloading it, so this is only sent while the model is idle.
    func unload(model: String) async -> Bool {
        let escaped = model.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed) ?? model
        guard let url = URL(string: "v1/models/\(escaped)/unload", relativeTo: base) else { return false }
        var request = URLRequest(url: url, timeoutInterval: 30)
        request.httpMethod = "POST"
        authorize(&request)
        guard let (_, response) = try? await session.data(for: request),
            let status = (response as? HTTPURLResponse)?.statusCode
        else { return false }
        return status == 200 || status == 202
    }

    private func fetch(_ path: String) async -> Result<Data, Failure> {
        guard let url = URL(string: path, relativeTo: base) else { return .failure(.unreachable) }
        var request = URLRequest(url: url)
        authorize(&request)
        guard let (data, response) = try? await session.data(for: request),
            let status = (response as? HTTPURLResponse)?.statusCode
        else { return .failure(.unreachable) }
        switch status {
        case 200: return .success(data)
        case 401, 403: return .failure(.refused)
        default: return .failure(.unreachable)
        }
    }

    private func authorize(_ request: inout URLRequest) {
        if let key = settings.apiKey { request.setValue("Bearer \(key)", forHTTPHeaderField: "Authorization") }
    }
}

/// Follows oMLX alongside Ollama. It does nothing on a Mac without oMLX's settings file, and checks for
/// that file now and then in case oMLX is installed later.
@MainActor
final class OMLXMonitor {
    private static let settingsInterval: TimeInterval = 30
    private static let retryInterval: TimeInterval = 2
    /// Polling stays quick this long after a request, so an agent's next one is timed closely.
    private static let quickPollWindow: TimeInterval = 30

    private(set) var isInstalled = false
    private(set) var isOnline = false
    private(set) var version: String?
    private(set) var processID: pid_t?
    /// Set while oMLX answers but turns down the key, so its activity can't be read.
    private(set) var problem: String?
    private(set) var tracker = OMLXTracker()
    private(set) var contextLengths: [String: Int] = [:]

    private var client: OMLXClient?
    private var settingsReadAt = Date.distantPast
    private var nextAttempt = Date.distantPast
    private var loadedIDs: [String] = []
    private var isRefreshing = false

    /// Readings have to be taken in order, so a call made while one is under way returns at once.
    func refresh() async {
        guard !isRefreshing else { return }
        isRefreshing = true
        defer { isRefreshing = false }
        let now = Date()
        if now.timeIntervalSince(settingsReadAt) >= Self.settingsInterval { readSettings(at: now) }
        guard let client else {
            disconnect()
            return
        }
        // A refused key is retried slowly, since oMLX logs every refusal.
        guard (isOnline && problem == nil) || now >= nextAttempt else { return }

        let reading = await client.activity()
        // oMLX measures the elapsed times as it answers, which under load can be well after the request went
        // out, so the reading is dated when the answer arrived.
        let readAt = Date()
        switch reading {
        case .success(let activity):
            if !isOnline || problem != nil { await connected(client) }
            isOnline = true
            problem = nil
            // Requests are measured against the totals, so a first set is needed before any finish.
            if tracker.needsTotals { tracker.settle(totals: await client.totals(), at: Date()) }
            if tracker.update(activity, at: readAt) {
                tracker.settle(totals: await client.totals(), at: Date())
            }
            let ids = activity.models.filter { !$0.isLoading }.map(\.id)
            if ids != loadedIDs {
                loadedIDs = ids
                if let lengths = await client.contextLengths() { contextLengths = lengths }
            }
        case .failure(.refused):
            // The key may have changed since it was read.
            if problem == nil { readSettings(at: now) }
            disconnect()
            isOnline = true
            problem =
                client.settings.apiKey == nil
                ? "oMLX has no API key, which Ollameter needs to read its activity. Set one in oMLX's admin page."
                : "oMLX turned down the API key in its settings, so Ollameter can't read its activity."
            nextAttempt = now.addingTimeInterval(Self.settingsInterval)
        case .failure(.unreachable):
            disconnect()
            nextAttempt = now.addingTimeInterval(Self.retryInterval)
        }
    }

    var isRecentlyActive: Bool {
        guard let last = tracker.lastActiveAt else { return false }
        return Date().timeIntervalSince(last) < Self.quickPollWindow
    }

    func snapshot(at now: Date) -> LiveSnapshot {
        guard isOnline else {
            var snapshot = LiveSnapshot()
            snapshot.phase = .offline
            return snapshot
        }
        guard problem == nil else { return LiveSnapshot() }
        return tracker.snapshot(at: now, contextLengths: contextLengths)
    }

    func loadedModels(at now: Date) -> [LoadedModel] {
        tracker.loadedModels(at: now, contextLengths: contextLengths)
    }

    func notices(at now: Date) -> [Notice] {
        if let problem { return [Notice(id: "omlx-key", severity: .warning, text: problem, at: now)] }
        return tracker.notices(at: now)
    }

    func unload(model: String) async -> Bool {
        await client?.unload(model: model) ?? false
    }

    private func connected(_ client: OMLXClient) async {
        processID = await client.processID()
        let totals = await client.totals()
        version = totals?.version
        if let totals, tracker.needsTotals { tracker.settle(totals: totals, at: Date()) }
        contextLengths = await client.contextLengths() ?? [:]
    }

    private func disconnect() {
        if isOnline { tracker.disconnect() }
        isOnline = false
        problem = nil
        processID = nil
        loadedIDs = []
    }

    private func readSettings(at now: Date) {
        settingsReadAt = now
        let home = FileManager.default.homeDirectoryForCurrentUser
        let recorded = try? String(contentsOf: OMLXSettings.recordedBaseFile(home: home), encoding: .utf8)
        let base = OMLXSettings.baseDirectory(
            environment: ProcessInfo.processInfo.environment, home: home, recorded: recorded)
        guard let data = try? Data(contentsOf: base.appendingPathComponent("settings.json")),
            let settings = OMLXSettings.parse(data)
        else {
            isInstalled = false
            client = nil
            return
        }
        isInstalled = true
        if client?.settings != settings { client = OMLXClient(settings: settings) }
    }
}
