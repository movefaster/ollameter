using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using Ollameter.Core;

namespace Ollameter;

/// <summary>
/// Talks to Magnitude on this PC over the local API its own app and command line use. It needs no key from the
/// same computer.
/// </summary>
internal sealed class MagnitudeClient
{
    public enum Failure { None, Unreachable, TimedOut, Restarted, Unreadable }

    public int Port { get; }
    private readonly Uri baseUri;
    private readonly HttpClient client;

    public MagnitudeClient(int port)
    {
        Port = port;
        baseUri = new Uri($"http://127.0.0.1:{port}/");
        // A system proxy, such as one a VPN app sets, mustn't see requests to this PC's own Magnitude.
        client = new HttpClient(new SocketsHttpHandler { UseProxy = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<MagnitudeInstance?> Health()
    {
        var (data, _) = await Send(new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, "health")), TimeSpan.FromSeconds(3));
        return data is null ? null : MagnitudeJson.Health(data);
    }

    public async Task<(byte[]? Data, Failure Failure)> Call(MagnitudeInstance instance, string method, string? modelId = null, double seconds = 3)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "rpc"))
        {
            Content = new ByteArrayContent(MagnitudeJson.Request(method, modelId)) { Headers = { { "Content-Type", "application/ndjson" } } },
        };
        // Names the service this is meant for, so one that has restarted since says so instead of answering.
        request.Headers.Add("x-magnitude-acn-id", instance.Id);
        return await Send(request, TimeSpan.FromSeconds(seconds));
    }

    private async Task<(byte[]? Data, Failure Failure)> Send(HttpRequestMessage request, TimeSpan limit)
    {
        using var sent = request;
        using var timeout = new CancellationTokenSource(limit);
        try
        {
            using var response = await client.SendAsync(request, timeout.Token);
            if (response.StatusCode == HttpStatusCode.Conflict) return (null, Failure.Restarted);
            // It answers 503 while it starts and stops.
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable) return (null, Failure.Unreachable);
            return response.IsSuccessStatusCode
                ? (await response.Content.ReadAsByteArrayAsync(timeout.Token), Failure.None)
                : (null, Failure.Unreadable);
        }
        catch (OperationCanceledException)
        {
            return (null, Failure.TimedOut);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            return (null, Failure.Unreachable);
        }
    }
}

/// <summary>
/// Reads finished requests from the history Magnitude keeps, with the SQLite that comes with Windows. It's opened
/// read-only for each look and closed again, so Magnitude can always tidy or replace the file.
/// </summary>
internal static class MagnitudeHistory
{
    private const int Row = 100;
    private const int Done = 101;
    private const int Null = 5;
    private const int OpenReadOnly = 0x1;
    private const int OpenNoMutex = 0x8000;

    private const string Columns = "rowid, model, completed_at, input, cached, output, generation_ms, first_token_ms, complete";

    /// <summary>The newest <paramref name="limit"/> requests after a row, oldest first. Null if the history can't be read.</summary>
    public static List<MagnitudeUsage>? Read(string path, long afterRow, int limit)
    {
        if (!File.Exists(path)) return null;
        var database = IntPtr.Zero;
        var statement = IntPtr.Zero;
        try
        {
            if (sqlite3_open_v2(Utf8(path), out database, OpenReadOnly | OpenNoMutex, IntPtr.Zero) != 0) return null;
            sqlite3_busy_timeout(database, 100);
            var query = $"SELECT {Columns} FROM usage WHERE rowid > ?1 ORDER BY rowid DESC LIMIT ?2";
            if (sqlite3_prepare_v2(database, Utf8(query), -1, out statement, IntPtr.Zero) != 0) return null;
            sqlite3_bind_int64(statement, 1, afterRow);
            sqlite3_bind_int64(statement, 2, limit);
            var rows = new List<MagnitudeUsage>();
            int step;
            while ((step = sqlite3_step(statement)) == Row)
            {
                rows.Add(new MagnitudeUsage(
                    sqlite3_column_int64(statement, 0),
                    Marshal.PtrToStringUTF8(sqlite3_column_text(statement, 1)) ?? "",
                    DateTimeOffset.FromUnixTimeMilliseconds((long)sqlite3_column_double(statement, 2)),
                    Integer(statement, 3), Integer(statement, 4), Integer(statement, 5),
                    Number(statement, 6), Number(statement, 7),
                    sqlite3_column_int64(statement, 8) != 0));
            }
            if (step != Done) return null;
            rows.Reverse();
            return rows;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or ArgumentOutOfRangeException)
        {
            return null;
        }
        finally
        {
            if (statement != IntPtr.Zero) sqlite3_finalize(statement);
            if (database != IntPtr.Zero) sqlite3_close_v2(database);
        }
    }

    private static int? Integer(IntPtr statement, int column) => sqlite3_column_type(statement, column) == Null
        ? null : (int)Math.Clamp(sqlite3_column_int64(statement, column), 0, int.MaxValue);

    private static double? Number(IntPtr statement, int column) =>
        sqlite3_column_type(statement, column) == Null ? null : sqlite3_column_double(statement, column);

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text + "\0");

    [DllImport("winsqlite3.dll")] private static extern int sqlite3_open_v2(byte[] path, out IntPtr database, int flags, IntPtr vfs);
    [DllImport("winsqlite3.dll")] private static extern int sqlite3_close_v2(IntPtr database);
    [DllImport("winsqlite3.dll")] private static extern int sqlite3_busy_timeout(IntPtr database, int milliseconds);
    [DllImport("winsqlite3.dll")]
    private static extern int sqlite3_prepare_v2(IntPtr database, byte[] query, int length, out IntPtr statement, IntPtr tail);
    [DllImport("winsqlite3.dll")] private static extern int sqlite3_bind_int64(IntPtr statement, int index, long value);
    [DllImport("winsqlite3.dll")] private static extern int sqlite3_step(IntPtr statement);
    [DllImport("winsqlite3.dll")] private static extern int sqlite3_finalize(IntPtr statement);
    [DllImport("winsqlite3.dll")] private static extern int sqlite3_column_type(IntPtr statement, int column);
    [DllImport("winsqlite3.dll")] private static extern long sqlite3_column_int64(IntPtr statement, int column);
    [DllImport("winsqlite3.dll")] private static extern double sqlite3_column_double(IntPtr statement, int column);
    [DllImport("winsqlite3.dll")] private static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
}

/// <summary>
/// Follows Magnitude alongside Ollama. It does nothing on a PC without Magnitude's folder, and checks for that
/// now and then in case Magnitude is installed later. Everything here runs on the UI thread.
/// </summary>
internal sealed class MagnitudeMonitor
{
    private static readonly TimeSpan SettingsInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan UnreadableRetryInterval = TimeSpan.FromSeconds(30);
    // Timings come from Magnitude's history, so looking more often wouldn't make them any better.
    private static readonly TimeSpan ReadingFloor = TimeSpan.FromMilliseconds(450);
    private static readonly TimeSpan ActiveWindow = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan IdleHistoryInterval = TimeSpan.FromSeconds(10);
    // Reading the catalog holds up the service that relays Magnitude's tokens, so it's read when the log says a
    // model came or went, while one loads, and otherwise only now and then with nothing running.
    private static readonly TimeSpan ModelRefreshFloor = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ModelLoadingInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ModelRefreshCeiling = TimeSpan.FromMinutes(2);
    private const int TimeoutLimit = 3;
    private const int HistoryLimit = 200;

    private readonly string directory = Environment.GetEnvironmentVariable("OLLAMETER_MAGNITUDE_DIRECTORY") is { Length: > 0 } chosen
        ? chosen
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".magnitude");

    private MagnitudeClient? client;
    private MagnitudeInstance? instance;
    private LogTailer? log;
    private readonly List<CompletedRequest> finished = [];
    private DateTime settingsReadAt = DateTime.MinValue;
    private DateTime nextAttempt = DateTime.MinValue;
    private DateTime lastReading = DateTime.MinValue;
    private DateTime lastModels = DateTime.MinValue;
    private DateTime lastHistory = DateTime.MinValue;
    private bool modelsStale = true;
    private bool unloading;
    private int timeouts;
    private long lastRow;
    private Task refreshing = Task.CompletedTask;

    public bool IsInstalled { get; private set; }
    public bool IsOnline { get; private set; }
    public string? Version => instance?.Version;
    public MagnitudeTracker Tracker { get; } = new();
    /// <summary>Set while Magnitude answers in a way this version of the app can't read.</summary>
    private string? problem;

    public bool IsActive => IsOnline && (Tracker.Running > 0 || Tracker.Models.Any(model => model.IsLoading)
        || (Tracker.LastActiveAt is { } last && DateTimeOffset.UtcNow - last < ActiveWindow));

    /// <summary>
    /// Takes a new reading, waiting only briefly for it. A Magnitude that's slow to answer, or a port nothing
    /// listens on, mustn't hold up Ollama's numbers.
    /// </summary>
    public async Task Refresh()
    {
        if (refreshing.IsCompleted)
        {
            if (DateTime.UtcNow - lastReading < ReadingFloor) return;
            refreshing = Read();
        }
        await Task.WhenAny(refreshing, Task.Delay(300));
    }

    private async Task Read()
    {
        try
        {
            await ReadOnce();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Magnitude updates itself, so anything it starts doing differently must only cost its own numbers.
            Marks.Add("magnitude failed: " + exception);
            Disconnect();
            nextAttempt = DateTime.UtcNow + UnreadableRetryInterval;
        }
        lastReading = DateTime.UtcNow;
    }

    private async Task ReadOnce()
    {
        var now = DateTime.UtcNow;
        if (now - settingsReadAt >= SettingsInterval) await ReadSettings();
        if (client is not { } server)
        {
            Disconnect();
            return;
        }
        if (now < nextAttempt) return;

        if (instance is not { } current)
        {
            if (await server.Health() is not { } found)
            {
                Disconnect();
                nextAttempt = DateTime.UtcNow + RetryInterval;
                return;
            }
            instance = current = found;
            modelsStale = true;
            log = new LogTailer(Path.Combine(directory, "logs", "inference.log"));
            await Task.Run(() => log.OpenAtEnd(0));
        }

        var (data, failure) = await server.Call(current, "GetServiceActivity");
        var running = data is null ? null : MagnitudeJson.ActiveRequests(data);
        if (data is not null && running is null) failure = MagnitudeClient.Failure.Unreadable;
        switch (failure)
        {
            case MagnitudeClient.Failure.Restarted:
                // A new service, such as after Magnitude updated itself. The next reading finds it.
                instance = null;
                Tracker.Disconnect();
                return;
            case MagnitudeClient.Failure.TimedOut when ++timeouts < TimeoutLimit:
                return;
            case MagnitudeClient.Failure.Unreachable or MagnitudeClient.Failure.TimedOut:
                Disconnect();
                nextAttempt = DateTime.UtcNow + RetryInterval;
                return;
            case MagnitudeClient.Failure.Unreadable:
                ShowUnreadable(current);
                return;
        }
        timeouts = 0;
        IsOnline = true;
        problem = null;
        Tracker.UpdateRunning(running!.Value, DateTimeOffset.UtcNow);

        await ReadLog();
        if (ModelsAreDue(DateTime.UtcNow) && !await ReadModels(server, current)) return;
        if (IsActive || DateTime.UtcNow - lastHistory >= IdleHistoryInterval) await ReadHistory();
    }

    private async Task ReadLog()
    {
        if (log is not { } tailer) return;
        foreach (var line in await Task.Run(tailer.ReadNew))
        {
            if (MagnitudeLog.Residency(line) is not { } change) continue;
            // Most of these lines only say that a loaded model's share of memory changed.
            var known = Tracker.Models.FirstOrDefault(model => model.Id == change.Model);
            var shown = known is null ? null : known.IsLoading ? MagnitudeLog.Loading : MagnitudeLog.Ready;
            if (change.State != shown && !(shown is null && change.State is not (MagnitudeLog.Loading or MagnitudeLog.Ready))) modelsStale = true;
        }
    }

    private bool ModelsAreDue(DateTime now)
    {
        var age = now - lastModels;
        if (age < ModelRefreshFloor) return false;
        if (modelsStale || unloading) return true;
        if (Tracker.Models.Any(model => model.IsLoading)) return age >= ModelLoadingInterval;
        return Tracker.Running == 0 && age >= ModelRefreshCeiling;
    }

    private async Task<bool> ReadModels(MagnitudeClient server, MagnitudeInstance current)
    {
        lastModels = DateTime.UtcNow;
        modelsStale = false;
        var (data, failure) = await server.Call(current, "GetModelCatalog", seconds: 5);
        if (data is null && failure != MagnitudeClient.Failure.Unreadable)
        {
            modelsStale = true;
            return true;
        }
        if (data is null || await Task.Run(() => MagnitudeJson.Models(data)) is not { } models)
        {
            ShowUnreadable(current);
            return false;
        }
        Tracker.UpdateModels(models, DateTimeOffset.UtcNow);
        return true;
    }

    private async Task ReadHistory()
    {
        lastHistory = DateTime.UtcNow;
        var path = Path.Combine(directory, "serving-usage.sqlite");
        var after = lastRow;
        if (await Task.Run(() => MagnitudeHistory.Read(path, after, HistoryLimit)) is not { } rows) return;
        if (rows.Count > 0) lastRow = rows[^1].Row;
        finished.AddRange(Tracker.Record(rows, DateTimeOffset.UtcNow));
    }

    /// <summary>The requests that finished since this was last called.</summary>
    public List<CompletedRequest> TakeFinished()
    {
        List<CompletedRequest> taken = [.. finished];
        finished.Clear();
        return taken;
    }

    public LiveSnapshot Snapshot(DateTimeOffset now) =>
        !IsOnline ? new LiveSnapshot { Phase = Phase.Offline } : problem is not null ? new LiveSnapshot() : Tracker.Snapshot(now);

    public List<Notice> Notices(DateTimeOffset now) =>
        problem is { } text ? [new Notice("magnitude-unreadable", NoticeSeverity.Warning, text, now)] : Tracker.Notices(now);

    /// <summary>Stops a model the way <c>magnitude models stop</c> does. Only sent while no request is running, since it would end it.</summary>
    /// <returns>Null when a request got in first or the model had already gone, and otherwise whether Magnitude stopped it.</returns>
    public async Task<bool?> Unload(string name)
    {
        // What the window showed can be a moment old, so it's checked again right before acting.
        while (!refreshing.IsCompleted) await refreshing;
        refreshing = Read();
        await refreshing;
        if (Tracker.Running > 0 || client is not { } server || instance is not { } current) return null;
        if (Tracker.Models.FirstOrDefault(model => model.Name == name && !model.IsLoading) is not { } loaded) return null;
        unloading = true;
        try
        {
            var (data, _) = await server.Call(current, "StopLocalModel", loaded.Id, seconds: 30);
            modelsStale = true;
            return data is not null && MagnitudeJson.Stopped(data) is not null;
        }
        finally
        {
            unloading = false;
        }
    }

    private void ShowUnreadable(MagnitudeInstance current)
    {
        Tracker.Disconnect();
        IsOnline = true;
        problem = $"Magnitude{(current.Version is { } version ? " " + version : "")} answers differently from the versions Ollameter knows, so its activity can't be shown.";
        nextAttempt = DateTime.UtcNow + UnreadableRetryInterval;
    }

    private void Disconnect()
    {
        Tracker.Disconnect();
        IsOnline = false;
        problem = null;
        instance = null;
        timeouts = 0;
    }

    private async Task ReadSettings()
    {
        settingsReadAt = DateTime.UtcNow;
        var (installed, port) = await Task.Run(() =>
        {
            if (!Directory.Exists(directory)) return (false, 0);
            byte[]? configuration = null;
            try { configuration = File.ReadAllBytes(Path.Combine(directory, "config.json")); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            return (true, MagnitudeSettings.Port(
                Environment.GetEnvironmentVariable("MAGNITUDE_PORT"), configuration is null ? null : (ReadOnlyMemory<byte>)configuration));
        });
        IsInstalled = installed;
        if (!installed)
        {
            client = null;
            return;
        }
        if (client?.Port == port) return;
        client = new MagnitudeClient(port);
        instance = null;
    }
}
