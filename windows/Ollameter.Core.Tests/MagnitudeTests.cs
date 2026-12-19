using System.Text;

namespace Ollameter.Core.Tests;

public class ServerTests
{
    [Theory]
    [InlineData(null, "Ollama")]
    [InlineData("ollama", "Ollama")]
    [InlineData("omlx", "oMLX")]
    [InlineData("magnitude", "Magnitude")]
    [InlineData("newer", "newer")]
    public void Names(string? id, string name) => Assert.Equal(name, ModelServer.DisplayName(id));

    [Fact]
    public void NotRunningReadsAsASentence()
    {
        Assert.Equal("Ollama isn't running", ModelServer.NotRunning(null));
        Assert.Equal("Magnitude isn't running", ModelServer.NotRunning(["magnitude"]));
        Assert.Equal("Ollama and Magnitude aren't running", ModelServer.NotRunning(["ollama", "magnitude"]));
    }

    private static string Choose(string current, (Phase Phase, bool Models) ollama, (Phase Phase, bool Models) magnitude) =>
        ServerFocus.Choose(current, [new("ollama", ollama.Phase, ollama.Models), new("magnitude", magnitude.Phase, magnitude.Models)]);

    [Fact]
    public void TheBusierServerIsShown()
    {
        Assert.Equal("magnitude", Choose("ollama", (Phase.Idle, true), (Phase.Generating, true)));
        Assert.Equal("ollama", Choose("magnitude", (Phase.Prefill, true), (Phase.Loading, false)));
        Assert.Equal("magnitude", Choose("ollama", (Phase.Idle, false), (Phase.Idle, true)));
        Assert.Equal("ollama", Choose("magnitude", (Phase.Idle, false), (Phase.Offline, false)));
    }

    [Fact]
    public void ATieStaysPut()
    {
        Assert.Equal("ollama", Choose("ollama", (Phase.Idle, true), (Phase.Idle, true)));
        Assert.Equal("magnitude", Choose("magnitude", (Phase.Generating, true), (Phase.Generating, true)));
        Assert.Equal("ollama", Choose("ollama", (Phase.Offline, false), (Phase.Offline, false)));
    }
}

public class SpeedHistoryTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private static SpeedHistory Zeros(int count, int limit = 60)
    {
        var history = new SpeedHistory(limit);
        for (var second = 0; second < count; second++) history.Add(0, Start.AddSeconds(second));
        return history;
    }

    [Fact]
    public void FillsOnlyTheStretchTheRequestGeneratedIn()
    {
        var history = Zeros(6);
        history.Fill(Start.AddSeconds(1.5), Start.AddSeconds(4.2), 30);
        Assert.Equal([0, 0, 30, 30, 30, 0], history.Values);
    }

    [Fact]
    public void AStretchBetweenSamplesStillShows()
    {
        var history = Zeros(4);
        history.Fill(Start.AddSeconds(1.2), Start.AddSeconds(1.7), 30);
        Assert.Equal([0, 0, 30, 0], history.Values);
    }

    [Fact]
    public void KeepsTheNewestSamples()
    {
        var history = Zeros(5, limit: 3);
        history.Add(9, Start.AddSeconds(5));
        Assert.Equal([0, 0, 9], history.Values);
        history.Fill(Start.AddSeconds(-60), Start.AddSeconds(-30), 5);
        Assert.Equal([5, 0, 9], history.Values);
    }
}

/// <summary>Answers are shaped like those of Magnitude 0.3.41 on Windows.</summary>
public class MagnitudeJsonTests
{
    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static byte[] Success(string value) =>
        Utf8("""{"_tag":"Exit","requestId":"1","exit":{"_tag":"Success","value":""" + value + "}}\n");

    [Fact]
    public void PortFollowsMagnitudesOwnOrder()
    {
        var configuration = Utf8("""{"network":{"enabled":true,"port":10200,"apiKey":"not-read"}}""");
        Assert.Equal(10300, MagnitudeSettings.Port("10300", configuration));
        Assert.Equal(10200, MagnitudeSettings.Port(null, configuration));
        Assert.Equal(10200, MagnitudeSettings.Port("70000", configuration));
        Assert.Equal(10100, MagnitudeSettings.Port(null, Utf8("""{"network":{"enabled":true}}""")));
        Assert.Equal(10100, MagnitudeSettings.Port(null, Utf8("{ half a file")));
        Assert.Equal(10100, MagnitudeSettings.Port(null, null));
    }

    [Fact]
    public void HealthNamesTheInstance()
    {
        Assert.Equal(
            new MagnitudeInstance("abc123", "0.3.41"),
            MagnitudeJson.Health(Utf8("""{"service":"magnitude-acn","version":"0.3.41","id":"abc123","pid":4,"state":{"_tag":"Ready"},"rpcVersion":28}""")));
        Assert.Null(MagnitudeJson.Health(Utf8("""{"service":"magnitude-acn","version":"0.3.41","id":"abc123","state":{"_tag":"Starting"}}""")));
        Assert.Null(MagnitudeJson.Health(Utf8("""{"service":"something-else","id":"abc123","state":{"_tag":"Ready"}}""")));
        Assert.Null(MagnitudeJson.Health(Utf8("<!doctype html>")));
    }

    [Fact]
    public void RequestsAreOneLineEach()
    {
        var body = Encoding.UTF8.GetString(MagnitudeJson.Request("StopLocalModel", "hf:example/model.gguf"));
        Assert.Equal(
            """{"_tag":"Request","id":"1","tag":"StopLocalModel","payload":{"modelId":"hf:example/model.gguf"},"headers":[]}""" + "\n", body);
        Assert.Contains("\"payload\":{}", Encoding.UTF8.GetString(MagnitudeJson.Request("GetServiceActivity")));
    }

    [Fact]
    public void ActiveRequests()
    {
        Assert.Equal(2, MagnitudeJson.ActiveRequests(Success("""{"inferenceRequests":2}""")));
        Assert.Null(MagnitudeJson.ActiveRequests(Success("""{"renamed":2}""")));
        Assert.Null(MagnitudeJson.ActiveRequests(Utf8("""{"_tag":"Exit","requestId":"1","exit":{"_tag":"Failure","cause":{}}}""")));
        Assert.Null(MagnitudeJson.ActiveRequests(Utf8("nonsense")));
        Assert.Null(MagnitudeJson.ActiveRequests(Utf8("")));
    }

    [Fact]
    public void Stopped()
    {
        Assert.True(MagnitudeJson.Stopped(Success("""{"stopped":true}""")));
        Assert.False(MagnitudeJson.Stopped(Success("""{"stopped":false}""")));
        Assert.Null(MagnitudeJson.Stopped(Success("{}")));
    }

    private static string Entry(string id, string name, string residency) =>
        $$"""{"_tag":"Local","product":{"modelId":"{{id}}","presentation":{"displayName":"{{name}}","variantLabel":"Q4_K_M"},"""
        + "\"acquisitionState\":{\"_tag\":\"Installed\",\"residencyState\":" + residency + "}}}";

    private const string Loaded = """
        {"_tag":"Ready","allocation":{"contextWindowTokens":262144,"memoryDomains":[
        {"memoryDomainId":"device-memory:uuid:1","modelBytes":6000,"contextBytes":3000,"computeBytes":900,"auxiliaryBytes":100},
        {"memoryDomainId":"system","modelBytes":4000,"contextBytes":0,"computeBytes":50,"auxiliaryBytes":0}],
        "streaming":{"experts":256,"slots":68,"diskBytes":700}}}
        """;

    [Fact]
    public void CatalogKeepsTheModelsInMemory()
    {
        string[] entries =
        [
            Entry("a", "Asleep 4B", """{"_tag":"Unloaded"}"""),
            Entry("b", "Example 35B", Loaded.ReplaceLineEndings("")),
            Entry("c", "Arriving 8B", """{"_tag":"Loading","stage":"loading_weights","fraction":0.45}"""),
            """{"_tag":"Local","product":{"modelId":"d","acquisitionState":{"_tag":"NotInstalled"}}}""",
            """{"_tag":"Cloud"}""",
        ];
        var models = MagnitudeJson.Models(Success("""{"_tag":"Ready","models":[""" + string.Join(",", entries) + "]}"));
        Assert.NotNull(models);
        Assert.Equal(["b", "c"], models.Select(model => model.Id));
        Assert.Equal(
            new MagnitudeModel("b", "Example 35B")
            {
                Quantization = "Q4_K_M", ContextLength = 262_144, GpuBytes = 10_000, RamBytes = 4_050, DiskBytes = 700,
            }, models[0]);
        Assert.True(models[1].IsLoading);
        Assert.Equal(0.45, models[1].LoadFraction);
        Assert.Equal("loading_weights", models[1].LoadStage);
    }

    [Fact]
    public void CatalogWithoutModelsYetIsEmptyRatherThanUnreadable()
    {
        Assert.Empty(MagnitudeJson.Models(Success("""{"_tag":"Loading"}"""))!);
        Assert.Null(MagnitudeJson.Models(Success("[]")));
    }

    [Fact]
    public void LogSaysWhenModelsComeAndGo()
    {
        const string Prefix = "2026-12-19T06:20:39.526755Z  INFO               tokio-rt-worker magnitude_service_server::residency: model residency ";
        Assert.Equal(
            ("folder:C:\\My Models\\example.gguf", "loading"),
            MagnitudeLog.Residency(Prefix + "transitioned model.id=folder:C:\\My Models\\example.gguf model.instance.id=instance-1 residency.state=\"loading\" residency.revision=79"));
        Assert.Equal(
            ("hf:example/model.gguf", "vacant"),
            MagnitudeLog.Residency(Prefix + "terminalized instance model.id=hf:example/model.gguf model.instance.id=instance-1 residency.state=\"vacant\" model.instance.lifecycle=Stopped { reason: UserStop } residency.revision=80"));
        Assert.Null(MagnitudeLog.Residency("2026-12-19T06:20:39.526755Z  INFO worker: memory grown micros=80 model.id=x model.instance.id=y"));
    }
}

public class MagnitudeTrackerTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private static DateTimeOffset At(double seconds) => Start.AddSeconds(seconds);

    private static MagnitudeModel Ready(string id = "a") =>
        new(id, "Example 35B") { ContextLength = 262_144, GpuBytes = 20UL << 30, RamBytes = 10UL << 30, Quantization = "Q4_K_M" };

    private static MagnitudeUsage Usage(
        long row, double completed, int input = 4_000, int cached = 3_000, int output = 201, double generation = 5_000, string model = "a") =>
        new(row, model, At(completed), input, cached, output, generation, 500, true);

    /// <summary>A tracker that has read an empty history and has one model loaded.</summary>
    private static MagnitudeTracker Tracker()
    {
        var tracker = new MagnitudeTracker();
        tracker.UpdateRunning(0, At(0));
        tracker.UpdateModels([Ready()], At(0));
        tracker.Record([], At(0));
        return tracker;
    }

    [Fact]
    public void ARunningRequestHasNoSpeedUntilItFinishes()
    {
        var tracker = Tracker();
        Assert.Equal(Phase.Idle, tracker.Snapshot(At(1)).Phase);
        tracker.UpdateRunning(1, At(2));
        var working = tracker.Snapshot(At(8));
        Assert.Equal(Phase.Generating, working.Phase);
        Assert.Equal(1, working.UnmeasuredRequests);
        Assert.Equal(6, working.PhaseElapsed);
        Assert.Null(working.LiveTps);

        var finished = Assert.Single(tracker.Record([Usage(1, 8)], At(8)));
        tracker.UpdateRunning(0, At(8));
        // 200 tokens in the 5 seconds after the first one.
        Assert.Equal(40, finished.GenerationTps);
        Assert.Equal(1_000, finished.EvaluatedTokens);
        Assert.Equal(2_000, finished.PromptTps);
        Assert.Equal(40, tracker.Stats.Generation.Average);
        Assert.Equal(tracker.Stats.Generation.Peak, tracker.Stats.Generation.Average);
        Assert.Equal(500, tracker.Stats.FirstTokenAverage);
        Assert.Equal(0.75, tracker.Stats.CacheFraction);

        var idle = tracker.Snapshot(At(9));
        Assert.Equal(Phase.Idle, idle.Phase);
        Assert.Null(idle.UnmeasuredRequests);
        Assert.Equal(4_201, idle.ContextUsed);
        Assert.Equal(262_144, idle.ContextSize);
    }

    [Fact]
    public void BackToBackRequestsEachGetTheirOwnClock()
    {
        var tracker = Tracker();
        tracker.UpdateRunning(1, At(0));
        var first = tracker.Snapshot(At(1)).TaskId;
        // The next one began before the count was read again, so it never dropped to zero.
        tracker.Record([Usage(1, 10)], At(10.4));
        tracker.UpdateRunning(1, At(10.5));
        var next = tracker.Snapshot(At(12));
        Assert.Equal(2, next.PhaseElapsed);
        Assert.NotEqual(first, next.TaskId);
    }

    [Fact]
    public void ARequestAlreadyRunningHasNoKnownStart()
    {
        var tracker = new MagnitudeTracker();
        tracker.UpdateRunning(1, At(0));
        tracker.UpdateModels([Ready()], At(0));
        // The history is read while it runs, and says nothing about when it began.
        tracker.Record([Usage(1, -600)], At(0));
        Assert.Equal(Phase.Generating, tracker.Snapshot(At(5)).Phase);
        Assert.Null(tracker.Snapshot(At(5)).PhaseElapsed);
        tracker.UpdateRunning(0, At(6));
        tracker.UpdateRunning(1, At(8));
        Assert.Equal(2, tracker.Snapshot(At(10)).PhaseElapsed);
    }

    [Fact]
    public void OneOfSeveralFinishingLeavesTheClockAlone()
    {
        var tracker = Tracker();
        tracker.UpdateRunning(2, At(0));
        tracker.UpdateRunning(1, At(10));
        tracker.Record([Usage(1, 10)], At(10));
        Assert.Equal(12, tracker.Snapshot(At(12)).PhaseElapsed);
    }

    [Fact]
    public void HistoryFillsInTheLatestModelsRequests()
    {
        var tracker = new MagnitudeTracker();
        var day = 86_400;
        var charted = tracker.Record(
            [Usage(1, -day * 2), Usage(2, -900, model: "b"), Usage(3, -600), Usage(4, -300), Usage(5, -60)], At(0));
        Assert.Empty(charted);
        Assert.Equal([5, 4, 3], tracker.Recent.Select(request => request.TaskId));
        Assert.Equal(3, tracker.Stats.Requests);
        // From when the first of them began.
        Assert.Equal(At(-605.5), tracker.Stats.Since);
        // The model was already loaded, so seeing it for the first time doesn't clear what was read.
        tracker.UpdateModels([Ready()], At(0));
        Assert.Equal(3, tracker.Stats.Requests);
    }

    [Fact]
    public void HistoryFromDaysAgoIsLeftOut()
    {
        var tracker = new MagnitudeTracker();
        tracker.Record([Usage(1, -200_000), Usage(2, -190_000)], At(0));
        Assert.Empty(tracker.Recent);
        Assert.Equal(0, tracker.Stats.Requests);
    }

    [Fact]
    public void ALoadStartsStatisticsAfresh()
    {
        var tracker = Tracker();
        tracker.Record([Usage(1, 5)], At(5));
        tracker.UpdateModels([], At(10));
        Assert.Equal(1, tracker.Stats.Requests);
        tracker.UpdateModels([Ready() with { IsLoading = true, LoadFraction = 0.3, LoadStage = "optimizing" }], At(20));
        var loading = tracker.Snapshot(At(21));
        Assert.Equal(Phase.Loading, loading.Phase);
        Assert.Equal("Example 35B", loading.LoadModel);
        Assert.Equal(0.3, loading.LoadFraction);
        Assert.Equal("Tuning the model for the GPU.", loading.LoadDetail);
        Assert.Empty(tracker.LoadedModels());
        tracker.UpdateModels([Ready()], At(30));
        Assert.Equal(0, tracker.Stats.Requests);
        Assert.Equal(At(30), tracker.Stats.Since);
        Assert.Empty(tracker.Recent);
        Assert.Null(tracker.Snapshot(At(31)).ContextUsed);
    }

    [Fact]
    public void AnotherModelsRequestsAreCountedSeparately()
    {
        var tracker = Tracker();
        tracker.Record([Usage(1, 5), Usage(2, 20, model: "b")], At(20));
        Assert.Equal(1, tracker.Stats.Requests);
        Assert.Equal(At(14.5), tracker.Stats.Since);
    }

    [Fact]
    public void CancelledRequestsAreNotCounted()
    {
        var tracker = Tracker();
        var cancelled = new MagnitudeUsage(1, "unknown", At(5), null, null, null, null, null, false);
        Assert.Empty(tracker.Record([cancelled, Usage(2, 6) with { IsComplete = false }], At(6)));
        Assert.Equal(0, tracker.Stats.Requests);
    }

    [Fact]
    public void AShortAnswerIsNotTheLastMeasuredSpeed()
    {
        var tracker = Tracker();
        tracker.Record([Usage(1, 5), Usage(2, 6, output: 2, generation: 130)], At(6));
        Assert.Equal(40, new MeterViewModel { Requests = tracker.Recent }.LastMeasuredTps);
        Assert.Null(new MeterViewModel().LastMeasuredTps);
    }

    [Fact]
    public void AOneTokenAnswerHasNoSpeed()
    {
        var tracker = Tracker();
        var request = Assert.Single(tracker.Record([Usage(1, 5, output: 1) with { GenerationMilliseconds = null }], At(5)));
        Assert.Equal(0, request.GenerationTps);
    }

    [Fact]
    public void TheShareInRamIsNotCalledCpuWork()
    {
        var tracker = Tracker();
        var loaded = Assert.Single(tracker.LoadedModels());
        Assert.Equal("magnitude", loaded.Server);
        Assert.Equal(30UL << 30, loaded.Size);
        Assert.Equal(10UL << 30, loaded.SizeRam);
        Assert.Empty(new MeterViewModel { Now = At(0), Models = [loaded] }.VisibleNotices);
        Assert.Empty(tracker.Notices(At(0)));
    }

    [Fact]
    public void ReadingFromDiskGetsANotice()
    {
        var tracker = new MagnitudeTracker();
        tracker.UpdateModels([Ready() with { DiskBytes = 13UL << 30 }], At(0));
        var notice = Assert.Single(tracker.Notices(At(0)));
        Assert.StartsWith("13.0 GB of Example 35B doesn't fit in memory", notice.Text);
    }

    [Fact]
    public void GoingAwayDropsWhatWasRunning()
    {
        var tracker = Tracker();
        tracker.UpdateRunning(1, At(0));
        tracker.Disconnect();
        Assert.Equal(Phase.Idle, tracker.Snapshot(At(1)).Phase);
        Assert.Empty(tracker.LoadedModels());
    }
}

public class MagnitudePresenterTests
{
    private static MeterViewModel Working(DateTimeOffset now) => new()
    {
        Now = now, Server = "magnitude", Servers = ["ollama", "magnitude"],
        Snapshot = new LiveSnapshot { Phase = Phase.Generating, UnmeasuredRequests = 1 },
        Hardware = new HardwareSample { GpuUtilization = 93 },
    };

    [Fact]
    public void WorkingShowsNoSpeed()
    {
        var presenter = new DisplayPresenter();
        var now = DateTimeOffset.UtcNow;
        var ollama = new MeterViewModel { Now = now, Snapshot = new LiveSnapshot { Phase = Phase.Generating, LiveTps = 27.4 } };
        presenter.Present(ollama);
        var result = presenter.Present(Working(now.AddSeconds(1)));
        Assert.Equal("busy", result.Text);
        Assert.Equal("Magnitude is working, GPU 93%", result.Summary);
        Assert.Equal(Phase.Generating, result.DisplayPhase);
        Assert.Null(result.HeldTps);
        // Ollama's speed from before isn't held up as Magnitude's.
        var idle = Working(now.AddSeconds(2));
        idle.Snapshot = new LiveSnapshot();
        Assert.Equal(Phase.Idle, presenter.Present(idle).DisplayPhase);
    }

    [Fact]
    public void SummariesNameTheServer()
    {
        var model = new MeterViewModel { Server = "magnitude", Servers = ["ollama", "magnitude"] };
        Assert.Equal("Magnitude is idle with no model loaded", new DisplayPresenter().Present(model).Summary);
        model.Snapshot = new LiveSnapshot { Phase = Phase.Loading, LoadFraction = 0.456 };
        Assert.Equal("Magnitude is loading a model, 45% done", new DisplayPresenter().Present(model).Summary);
        model.Snapshot = new LiveSnapshot { Phase = Phase.Offline };
        Assert.Equal("Ollama and Magnitude aren't running", new DisplayPresenter().Present(model).Summary);
    }

    [Fact]
    public void TheNewFieldsTravelWithTheFrame()
    {
        var sent = Working(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
        sent.Models = [new LoadedModel { Name = "Example 35B", Size = 30, SizeVram = 30, SizeRam = 10, Server = "magnitude" }];
        sent.Stats.Since = DateTimeOffset.FromUnixTimeSeconds(1_799_999_000);
        var received = SharedFrame.Decode(new SharedFrame("workstation", "0.6.0", sent).Encoded()).Frame!.Model;
        Assert.Equal("Magnitude", received.ServerName);
        Assert.True(received.NamesServers);
        Assert.Equal(1, received.Snapshot.UnmeasuredRequests);
        Assert.Equal(sent.Models[0], received.Models[0]);
        Assert.Equal(sent.Stats.Since, received.Stats.Since);
    }
}
