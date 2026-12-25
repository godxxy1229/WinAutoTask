using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;

namespace WinAutoTask.Setup;

/// <summary>Which account runs the check. The control pipe refuses network logons, and that rule stays.</summary>
internal enum ProbeRoute { Caller, LocalSystem }

/// <summary>One run of the installed service's read-only "--check --strict". ExitCode is null when it ran out of time.</summary>
internal readonly record struct ProbeRun(int? ExitCode, string Output);

/// <summary>How the check ended. Last is a fixed token for the setup log.</summary>
internal readonly record struct EngineCheck(bool Confirmed, string Last, int Attempts)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"attempts={Attempts} last={Last}");
}

/// <summary>Asks the new service for its state until it answers, stops, or the time budget ends. Only a paused answer passes.</summary>
internal static class EngineProbe
{
    internal const string Arguments = "--check --strict";
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    /// <summary>Limit of the first run. Each run that does not finish gives the next one this much more.</summary>
    internal static readonly TimeSpan RunLimit = TimeSpan.FromSeconds(5);
    static readonly TimeSpan ShortestRun = TimeSpan.FromSeconds(1);
    static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);

    // Exit codes of --check --strict. See StatusRules in the service.
    const int Disconnected = 2, Paused = 4, Protected = 6;

    /// <summary>
    /// SSH and WinRM give network logons, and stored-password tasks give batch logons. The pipe admits neither,
    /// even for administrators. Those sessions ask through LocalSystem, which the pipe already accepts.
    /// </summary>
    internal static ProbeRoute RouteFor(bool isSystem, IEnumerable<IdentityReference> groups)
    {
        bool network = false, interactive = false;
        foreach (var sid in groups.OfType<SecurityIdentifier>())
        {
            network |= sid.IsWellKnown(WellKnownSidType.NetworkSid);
            interactive |= sid.IsWellKnown(WellKnownSidType.InteractiveSid);
        }
        return !network && (isSystem || interactive) ? ProbeRoute.Caller : ProbeRoute.LocalSystem;
    }

    internal static ProbeRoute CurrentRoute()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return RouteFor(identity.IsSystem, identity.Groups ?? []);
    }

    internal static EngineCheck Confirm(Func<TimeSpan, ProbeRun> run, Func<bool> serviceActive, Func<TimeSpan> elapsed, Action<TimeSpan> wait)
    {
        int attempts = 0;
        var last = "none";
        var limit = RunLimit;
        while (true)
        {
            var left = Budget - elapsed();
            if (left < ShortestRun) return new(false, last, attempts);
            attempts++;
            var (code, output) = run(limit < left ? limit : left);
            switch (code)
            {
                // A cold start of the check itself can be slow. The service may still be fine.
                case null:
                    last = "no-answer";
                    limit += RunLimit;
                    break;
                // SCM Running precedes the worker's store open and pipe initialization.
                case Disconnected:
                    last = "disconnected";
                    break;
                // A protected instance must remain repairable through Diagnostics.
                case Paused:
                    return IsPaused(output, "paused") ? new(true, "paused", attempts) : new(false, "unreadable", attempts);
                case Protected:
                    return IsPaused(output, "protected") ? new(true, "protected", attempts) : new(false, "protected-not-paused", attempts);
                default:
                    return new(false, "code-" + code.Value.ToString(CultureInfo.InvariantCulture), attempts);
            }
            if (!serviceActive()) return new(false, "service-stopped", attempts);
            wait(Interval);
        }
    }

    /// <summary>The exit code and the printed line must agree.</summary>
    internal static bool IsPaused(string output, string state)
    {
        var line = output.TrimEnd('\r', '\n');
        if (line.AsSpan().ContainsAny('\r', '\n', '\t')) return false;
        var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields is [var first, ..] && first == "state=" + state &&
            fields.Count(f => f.StartsWith("state=", StringComparison.Ordinal)) == 1 &&
            fields.Count(f => f.StartsWith("paused=", StringComparison.Ordinal)) == 1 &&
            line.Contains(" paused=True ", StringComparison.Ordinal);
    }

    internal static ProbeRun RunAsCaller(SetupLayout layout, TimeSpan limit) => RunProcess(new ProcessStartInfo(layout.ServiceExe, Arguments)
    {
        WorkingDirectory = layout.AppDirectory
    }, limit);

    internal static ProbeRun RunProcess(ProcessStartInfo start, TimeSpan limit)
    {
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardOutput = true;
        var elapsed = Stopwatch.StartNew();
        using var probe = Process.Start(start) ?? throw new InvalidOperationException("The service check did not start.");
        // A busy thread pool can delay a pipe continuation even after the process
        // exits. Drain on a short-lived reader, within the same deadline as the check.
        var reader = probe.StandardOutput;
        var output = Task.Factory.StartNew(() =>
        {
            try { return reader.ReadToEnd(); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { return ""; }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        TimeSpan Remaining() => TimeSpan.FromTicks(Math.Max(0, limit.Ticks - elapsed.Elapsed.Ticks));
        if (probe.WaitForExit(Remaining()))
            return output.Wait(Remaining()) ? new(probe.ExitCode, output.Result) : new(null, "");
        try
        {
            probe.Kill(entireProcessTree: true);
            probe.WaitForExit(1000);
        }
        // It ended on its own in the meantime. The next run asks again.
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException) { }
        return new(null, "");
    }
}
