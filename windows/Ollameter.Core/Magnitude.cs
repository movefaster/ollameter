using System.Text.Json;

namespace Ollameter.Core;

/// <summary>Where Magnitude listens, worked out the way its own programs do.</summary>
public static class MagnitudeSettings
{
    public const int DefaultPort = 10100;

    /// <param name="environment">The <c>MAGNITUDE_PORT</c> variable.</param>
    /// <param name="configuration">
    /// Magnitude's config.json. It can also hold a network key, which other devices need and this PC doesn't, so
    /// nothing but the port is read.
    /// </param>
    public static int Port(string? environment, ReadOnlyMemory<byte>? configuration)
    {
        if (int.TryParse(environment, out var port) && IsPort(port)) return port;
        if (configuration is not { } data) return DefaultPort;
        try
        {
            using var document = JsonDocument.Parse(data);
            if (document.RootElement.Get("network")?.Get("port")?.Int() is { } configured && IsPort(configured)) return configured;
        }
        catch (JsonException)
        {
        }
        return DefaultPort;
    }

    private static bool IsPort(int value) => value is >= 1 and <= 65535;
}

/// <summary>A running Magnitude service. Its ID changes each time it starts, and every RPC call has to name it.</summary>
public readonly record struct MagnitudeInstance(string Id, string? Version);

/// <summary>A model Magnitude is loading or has loaded.</summary>
public sealed record MagnitudeModel(string Id, string Name)
{
    public string? Quantization { get; init; }
    public bool IsLoading { get; init; }
    /// <summary>How much of the load is done, from 0 to 1, and which part it's on.</summary>
    public double? LoadFraction { get; init; }
    public string? LoadStage { get; init; }
    public int? ContextLength { get; init; }
    public ulong GpuBytes { get; init; }
    /// <summary>What's kept in RAM and copied to the GPU as it's needed, so the GPU still does the work.</summary>
    public ulong RamBytes { get; init; }
    /// <summary>What fits in neither, and is read from disk each time it's needed.</summary>
    public ulong DiskBytes { get; init; }
}

/// <summary>One request from Magnitude's usage history. Counts are null when Magnitude couldn't tell.</summary>
public readonly record struct MagnitudeUsage(
    long Row, string Model, DateTimeOffset CompletedAt, int? InputTokens, int? CachedTokens, int? OutputTokens,
    double? GenerationMilliseconds, double? FirstTokenMilliseconds, bool IsComplete);

/// <summary>Decodes the parts of Magnitude's local API that the meter uses. Null means the data wasn't in the expected shape.</summary>
public static class MagnitudeJson
{
    /// <summary><c>GET /health</c>. Null too while the service is still starting.</summary>
    public static MagnitudeInstance? Health(ReadOnlyMemory<byte> data) => Read(data, root =>
        root.Get("service")?.Text() == "magnitude-acn" && root.Get("state")?.Get("_tag")?.Text() == "Ready" && root.Get("id")?.Text() is { } id
            ? new MagnitudeInstance(id, root.Get("version")?.Text())
            : (MagnitudeInstance?)null);

    /// <summary>The body for <c>POST /rpc</c>: one JSON message per line, though only one is ever sent.</summary>
    public static byte[] Request(string method, string? modelId = null)
    {
        var payload = new Dictionary<string, string>();
        if (modelId is not null) payload["modelId"] = modelId;
        var message = new Dictionary<string, object>
        {
            ["_tag"] = "Request", ["id"] = "1", ["tag"] = method, ["payload"] = payload, ["headers"] = Array.Empty<string>(),
        };
        return [.. JsonSerializer.SerializeToUtf8Bytes(message), (byte)'\n'];
    }

    /// <summary><c>GetServiceActivity</c>: how many requests Magnitude is answering.</summary>
    public static int? ActiveRequests(ReadOnlyMemory<byte> data) =>
        Result(data, value => value.Get("inferenceRequests")?.Int() is { } count && count >= 0 ? count : (int?)null);

    /// <summary><c>StopLocalModel</c>: false when there was nothing to stop.</summary>
    public static bool? Stopped(ReadOnlyMemory<byte> data) => Result(data, value => value.Get("stopped")?.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => (bool?)null,
    });

    /// <summary><c>GetModelCatalog</c>, reduced to the models that are loading or loaded.</summary>
    public static List<MagnitudeModel>? Models(ReadOnlyMemory<byte> data)
    {
        var found = new List<MagnitudeModel>();
        var understood = Result(data, value =>
        {
            // The catalog answers before it has looked for models, without the list.
            if (value.Get("models") is not { ValueKind: JsonValueKind.Array } entries) return value.Get("_tag")?.Text() is not null ? true : null;
            foreach (var entry in entries.EnumerateArray())
                if (entry.Get("product") is { } product && Model(product) is { } model) found.Add(model);
            return (bool?)true;
        });
        return understood is null ? null : found;
    }

    private static MagnitudeModel? Model(JsonElement product)
    {
        if (product.Get("modelId")?.Text() is not { } id) return null;
        if (product.Get("acquisitionState")?.Get("residencyState") is not { } residency) return null;
        var state = residency.Get("_tag")?.Text();
        if (state is not ("Requested" or "Loading" or "Ready")) return null;

        var presentation = product.Get("presentation");
        var model = new MagnitudeModel(id, presentation?.Get("displayName")?.Text() ?? id)
        {
            Quantization = presentation?.Get("variantLabel")?.Text(),
            IsLoading = state != "Ready",
            LoadFraction = residency.Get("fraction")?.Number(),
            LoadStage = residency.Get("stage")?.Text(),
        };
        if (residency.Get("allocation") is not { } allocation) return model;

        ulong gpu = 0, ram = 0;
        if (allocation.Get("memoryDomains") is { ValueKind: JsonValueKind.Array } domains)
        {
            foreach (var domain in domains.EnumerateArray())
            {
                var bytes = domain.Bytes("modelBytes") + domain.Bytes("contextBytes") + domain.Bytes("computeBytes") + domain.Bytes("auxiliaryBytes");
                if (domain.Get("memoryDomainId")?.Text() == "system") ram += bytes;
                else gpu += bytes;
            }
        }
        return model with
        {
            ContextLength = allocation.Get("contextWindowTokens")?.Int(),
            GpuBytes = gpu,
            RamBytes = ram,
            DiskBytes = allocation.Get("streaming")?.Bytes("diskBytes") ?? 0,
        };
    }

    /// <summary>The value an RPC call returned, from the line that ends it. Null if it failed.</summary>
    private static T? Result<T>(ReadOnlyMemory<byte> data, Func<JsonElement, T?> read) where T : struct
    {
        var rest = data;
        while (rest.Length > 0)
        {
            var newline = rest.Span.IndexOf((byte)'\n');
            var line = newline >= 0 ? rest[..newline] : rest;
            rest = newline >= 0 ? rest[(newline + 1)..] : default;
            if (line.Length == 0) continue;
            var result = Read(line, root =>
            {
                if (root.Get("_tag")?.Text() != "Exit" || root.Get("exit") is not { } exit || exit.Get("_tag")?.Text() != "Success") return null;
                return exit.Get("value") is { } value ? read(value) : null;
            });
            if (result is not null) return result;
        }
        return null;
    }

    private static T? Read<T>(ReadOnlyMemory<byte> data, Func<JsonElement, T?> read) where T : struct
    {
        try
        {
            using var document = JsonDocument.Parse(data);
            return read(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

internal static class JsonElementExtensions
{
    public static JsonElement? Get(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : null;

    public static string? Text(this JsonElement element) => element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    public static int? Int(this JsonElement element) =>
        element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var value) ? value : null;

    public static double? Number(this JsonElement element) =>
        element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var value) && double.IsFinite(value) ? value : null;

    /// <summary>A byte count, or zero where there isn't one.</summary>
    public static ulong Bytes(this JsonElement element, string name) =>
        element.Get(name) is { ValueKind: JsonValueKind.Number } value && value.TryGetUInt64(out var bytes) ? bytes : 0;
}

/// <summary>
/// Spots models loading and unloading in Magnitude's inference.log. Asking Magnitude instead holds up the service
/// that also relays its tokens for about a tenth of a second, so the log says when that's worth doing.
/// </summary>
public static class MagnitudeLog
{
    public const string Loading = "loading";
    public const string Ready = "ready";

    public static (string Model, string State)? Residency(string line)
    {
        if (!line.Contains("::residency: model residency ", StringComparison.Ordinal)) return null;
        return Between(line, " model.id=", " model.instance.id=") is { } model && Between(line, " residency.state=\"", "\"") is { } state
            ? (model, state)
            : null;
    }

    private static string? Between(string line, string before, string after)
    {
        var start = line.IndexOf(before, StringComparison.Ordinal);
        if (start < 0) return null;
        start += before.Length;
        var end = line.IndexOf(after, start, StringComparison.Ordinal);
        return end > start ? line[start..end] : null;
    }
}

/// <summary>
/// Turns Magnitude's readings into what the window shows. Magnitude reports a request's progress only to the
/// program that sent it. Anyone else learns that requests are running, and then exact counts and timings as each
/// one finishes.
/// </summary>
public sealed class MagnitudeTracker
{
    public const int RecentLimit = 40;
    /// <summary>How far back requests from before the meter started still count toward its statistics.</summary>
    public static readonly TimeSpan HistoryWindow = TimeSpan.FromHours(24);
    /// <summary>Less than this on disk is leftover experts that are rarely needed.</summary>
    private const ulong DiskNoticeBytes = 1UL << 30;

    private List<MagnitudeModel>? models;
    /// <summary>Null until the first reading, since a request already running then began at some unknown time.</summary>
    private int? running;
    private int mostRunning;
    private DateTimeOffset? runningSince;
    private int task;
    private int sequence;
    private bool hasHistory;
    private string? statsModel;
    private int? lastContext;

    public SessionStats Stats { get; private set; } = new();
    /// <summary>Newest first.</summary>
    public List<CompletedRequest> Recent { get; } = [];
    public IReadOnlyList<MagnitudeModel> Models => models ?? [];
    public int Running => running ?? 0;
    /// <summary>When a request was last seen, for checking often through an agent's bursts.</summary>
    public DateTimeOffset? LastActiveAt { get; private set; }

    public void UpdateRunning(int count, DateTimeOffset now)
    {
        if (count <= 0)
        {
            runningSince = null;
            mostRunning = 0;
        }
        else
        {
            if (Running == 0) Begin(running is null ? null : now);
            mostRunning = Math.Max(mostRunning, count);
            LastActiveAt = now;
        }
        running = Math.Max(count, 0);
    }

    private void Begin(DateTimeOffset? at)
    {
        runningSince = at;
        task += 1;
    }

    public void UpdateModels(List<MagnitudeModel> reading, DateTimeOffset now)
    {
        // As with Ollama, a model that has just loaded starts its statistics afresh.
        if (models is { } before && reading.Any(model => !model.IsLoading && !before.Any(old => old.Id == model.Id && !old.IsLoading)))
            Reset(now);
        models = reading;
    }

    /// <summary>
    /// Takes the requests that finished since the last call, oldest first, and returns those worth charting. The
    /// first call is the history from before the meter started, and only its latest model's requests are kept.
    /// </summary>
    public List<CompletedRequest> Record(IReadOnlyList<MagnitudeUsage> usage, DateTimeOffset now)
    {
        // Cancelled requests have no exact counts.
        var finished = usage.Where(entry => entry is { IsComplete: true, InputTokens: not null, OutputTokens: not null }).ToList();
        if (!hasHistory)
        {
            hasHistory = true;
            if (finished.Count == 0) return [];
            var model = finished[^1].Model;
            var first = finished.FindLastIndex(entry => entry.Model != model || now - entry.CompletedAt > HistoryWindow) + 1;
            foreach (var entry in finished.Skip(first)) Add(entry);
            return [];
        }
        return finished.Select(entry =>
        {
            // One at a time means whatever is running now began after this one ended.
            if (running == 1 && mostRunning == 1 && (runningSince is null || runningSince < entry.CompletedAt)) Begin(entry.CompletedAt);
            return Add(entry);
        }).ToList();
    }

    private CompletedRequest Add(MagnitudeUsage entry)
    {
        var prompt = Math.Max(entry.InputTokens ?? 0, 0);
        var generated = Math.Max(entry.OutputTokens ?? 0, 0);
        var evaluated = prompt - Math.Clamp(entry.CachedTokens ?? 0, 0, prompt);
        var promptMilliseconds = Math.Max(entry.FirstTokenMilliseconds ?? 0, 0);
        var generationMilliseconds = Math.Max(entry.GenerationMilliseconds ?? 0, 0);
        // Magnitude's clock starts at the first token, so that one isn't part of the speed. Its own figures agree.
        var timed = Math.Max(generated - 1, 0);

        if (entry.Model != statsModel)
        {
            if (statsModel is not null) Reset(null);
            statsModel = entry.Model;
        }
        Stats.Since ??= entry.CompletedAt.AddMilliseconds(-promptMilliseconds - generationMilliseconds);
        var request = new CompletedRequest
        {
            Sequence = sequence++, TaskId = (int)entry.Row, FinishedAt = entry.CompletedAt, PromptTokens = prompt,
            EvaluatedTokens = evaluated, PromptMilliseconds = promptMilliseconds,
            PromptTps = promptMilliseconds > 0 ? evaluated * 1000 / promptMilliseconds : 0,
            GeneratedTokens = generated, TimedTokens = timed, GenerationMilliseconds = generationMilliseconds,
            GenerationTps = generationMilliseconds > 0 ? timed * 1000 / generationMilliseconds : 0,
        };
        Recent.Insert(0, request);
        if (Recent.Count > RecentLimit) Recent.RemoveRange(RecentLimit, Recent.Count - RecentLimit);
        Stats.Record(request);
        lastContext = prompt + generated;
        return request;
    }

    private void Reset(DateTimeOffset? since)
    {
        Recent.Clear();
        Stats = new SessionStats { Since = since };
        statsModel = null;
        lastContext = null;
    }

    /// <summary>Magnitude went away, so there's no telling how the requests in progress ended.</summary>
    public void Disconnect()
    {
        models = null;
        running = null;
        mostRunning = 0;
        runningSince = null;
    }

    public LiveSnapshot Snapshot(DateTimeOffset now)
    {
        var snapshot = new LiveSnapshot();
        if (Models.FirstOrDefault(model => model.IsLoading) is { } loading)
        {
            snapshot.Phase = Phase.Loading;
            snapshot.LoadModel = loading.Name;
            snapshot.LoadFraction = loading.LoadFraction;
            snapshot.LoadStage = loading.LoadStage;
            return snapshot;
        }
        // Stays on the last request's while another runs, since a conversation usually carries on from there.
        if (lastContext is { } used && Models.FirstOrDefault(model => model.Id == statsModel)?.ContextLength is { } size)
        {
            snapshot.ContextUsed = used;
            snapshot.ContextSize = size;
        }
        if (Running == 0) return snapshot;
        snapshot.Phase = Phase.Generating;
        snapshot.UnmeasuredRequests = Running;
        snapshot.TaskId = task;
        snapshot.PhaseElapsed = runningSince is { } since ? Math.Max((now - since).TotalSeconds, 0) : null;
        return snapshot;
    }

    /// <summary>
    /// The loaded models as the window lists them. All of each counts as being on the GPU, because the part kept in
    /// RAM is copied there to run. Otherwise a viewer would warn that it's running on the CPU.
    /// </summary>
    public List<LoadedModel> LoadedModels() => Models.Where(model => !model.IsLoading).Select(model => new LoadedModel
    {
        Name = model.Name, Size = model.GpuBytes + model.RamBytes, SizeVram = model.GpuBytes + model.RamBytes,
        SizeRam = model.RamBytes > 0 ? model.RamBytes : null, ContextLength = model.ContextLength,
        Quantization = model.Quantization, Server = ModelServer.Magnitude,
    }).ToList();

    public List<Notice> Notices(DateTimeOffset now) => Models.Where(model => model.DiskBytes >= DiskNoticeBytes).Select(model => new Notice(
        $"magnitude-disk-{model.Name}", NoticeSeverity.Warning,
        $"{Format.Bytes(model.DiskBytes)} of {model.Name} doesn't fit in memory, so it's read from disk as needed, which is slow.", now)).ToList();
}
