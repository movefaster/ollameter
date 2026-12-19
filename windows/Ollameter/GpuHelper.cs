using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Ollameter.Core;

namespace Ollameter;

/// <summary>
/// Reads NVIDIA GPUs from a second copy of this program that does nothing else. When the graphics driver resets,
/// such as after a wake, NVIDIA's library can crash whatever program is calling it, and .NET can't catch that. This
/// way only the helper goes down, and a new one takes over.
/// </summary>
internal sealed class NvmlHelper
{
    public const string Argument = "--gpu-helper";
    private const string DetailRequest = "detail";
    private const string LoadRequest = "load";

    private static readonly TimeSpan AnswerWait = TimeSpan.FromMilliseconds(500);
    /// <summary>A helper this late with an answer is stuck in the driver.</summary>
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(6);

    private readonly RestartSchedule schedule = new();
    private readonly IntPtr job = Native.CreateKillOnCloseJob();
    private Process? process;
    private Task<string?>? answer;
    private DateTimeOffset askedAt;

    /// <summary>False on a PC without NVIDIA's driver, where there's nothing to ask.</summary>
    public bool IsAvailable { get; } = NvmlReader.LibraryPath is not null;
    public bool IsStruggling => schedule.IsStruggling;
    public int? ProcessId => process?.Id;
    public int Starts { get; private set; }

    /// <summary>Null while there's no answer, such as just after the helper starts. Called from one thread at a time.</summary>
    public GpuReading? Read(bool detail)
    {
        if (!IsAvailable) return null;
        var now = DateTimeOffset.UtcNow;
        if (process is null && (!schedule.MayStart(now) || !Start(now))) return null;
        try
        {
            if (answer is null)
            {
                process!.StandardInput.WriteLine(detail ? DetailRequest : LoadRequest);
                answer = process.StandardOutput.ReadLineAsync();
                askedAt = now;
            }
            // The caller has other readings to take, so a slow answer is picked up next time.
            if (!answer.Wait(AnswerWait))
            {
                if (DateTimeOffset.UtcNow - askedAt > AnswerLimit) Stop("stuck");
                return null;
            }
            var line = answer.Result;
            answer = null;
            if (line is not null && GpuReading.Parse(line) is { } reading) return reading;
            Stop("ended");
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or AggregateException)
        {
            Stop("ended");
        }
        return null;
    }

    private bool Start(DateTimeOffset now)
    {
        schedule.Started(now);
        try
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!, Argument)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            };
            // It allocates next to nothing, so it doesn't need a thread for collecting garbage in the background.
            start.Environment["DOTNET_gcConcurrent"] = "0";
            process = Process.Start(start);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            process = null;
        }
        if (process is null)
        {
            schedule.Failed(now);
            return false;
        }
        process.StandardInput.AutoFlush = true;
        // One stuck in the driver wouldn't notice this program ending, so Windows ends them together.
        if (job != IntPtr.Zero) Native.AssignProcessToJobObject(job, process.Handle);
        Starts += 1;
        return true;
    }

    private void Stop(string reason)
    {
        answer = null;
        if (process is not { } old) return;
        process = null;
        schedule.Failed(DateTimeOffset.UtcNow);
        Marks.Add($"gpu helper {old.Id} {reason}");
        try { old.Kill(); }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException) { }
        old.Dispose();
    }

    /// <summary>The helper's whole program: a line in asks for a reading, and a line out gives it. It ends with the one asking.</summary>
    public static int Run()
    {
        // A crash in the driver's library is expected here and handled, so Windows needn't report it or save a dump.
        Native.SetErrorMode(Native.SEM_FAILCRITICALERRORS | Native.SEM_NOGPFAULTERRORBOX | Native.SEM_NOOPENFILEERRORBOX);
        if (NvmlReader.Create() is not { } reader) return 1;
        using var input = new StreamReader(Console.OpenStandardInput());
        using var output = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        while (input.ReadLine() is { } request)
        {
            var reading = reader.Read(request == DetailRequest);
            // The driver no longer knows the GPUs it listed. Only starting over finds them again.
            if (reading.IsEmpty) return 2;
            output.WriteLine(reading.ToLine());
        }
        return 0;
    }
}
