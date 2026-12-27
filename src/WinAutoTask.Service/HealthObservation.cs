using System.Diagnostics;
using System.Security.AccessControl;
using WinAutoTask.Windows;

namespace WinAutoTask.Service;

// Values from one health task. Only Publish touches the evidence file.
internal sealed class HealthObservation
{
    internal readonly CallTiming Timing = new();
    internal long At, StartedAt, RunningAt;
    internal int Failures;
    internal bool CheckpointError;
    internal RecoveryStage Stages;
    internal ProbeResult Result;
    internal CallStage? Stage;

    internal void Fault(Exception error)
    {
        Result = ProbeResult.Other;
        Stage = null;
        try
        {
            Stage = CallFault.Stage(error);
            Result = CallFault.TimedOut(error) ? ProbeResult.Timeout : error switch
            {
                EndOfStreamException => ProbeResult.Closed,
                UnauthorizedAccessException => ProbeResult.Denied,
                InvalidDataException or System.Text.Json.JsonException => ProbeResult.BadData,
                IOException => ProbeResult.IO,
                _ => ProbeResult.Other
            };
        }
        catch { /* Exception data can be unavailable. */ }
    }

    internal ProbeSample Sample()
    {
        static ushort? Ms(long? from, long? to)
        {
            if (from == null || to == null || from > to) return null;
            var elapsed = Stopwatch.GetElapsedTime(from.Value, to.Value);
            return (ushort)Math.Min(ProbeSample.Limit, elapsed.Ticks / TimeSpan.TicksPerMillisecond);
        }

        var t = Timing;
        ushort total = Ms(t.Begin, t.End) ?? ushort.MaxValue;
        if (Stage == null) return new(At, Result, null, CheckpointError, total, null, null, null, null);
        return new(At, Result, Stage, CheckpointError, total,
            Ms(t.Connect, t.Verify ?? t.End), Ms(t.Verify, t.Write ?? t.End), Ms(t.Write, t.Read ?? t.End), Ms(t.Read, t.End));
    }

    bool ActionTaken => (Stages & (RecoveryStage.Stop | RecoveryStage.Charged)) != 0;
    bool Answered => Result is ProbeResult.Reply or ProbeResult.ErrorReply;

    internal HealthRecord Update(HealthRecord prior)
    {
        if (Failures is 1 or 3 || ActionTaken)
        {
            var next = prior with { Reply = default, Clean = default };
            if (Failures == 1) next = next with { First = Sample() };
            if (Failures == 3) next = next with { Third = Sample() };
            if (Failures == 3 || ActionTaken)
                next = next with { Control = new(Failures == 0 ? StartedAt : At, Failures, Stages, StartedAt, RunningAt) };
            return next;
        }
        if (!Answered || prior == default || prior.Clean != default) return prior;
        var reply = Sample();
        return prior with
        {
            Reply = prior.Reply == default ? reply : prior.Reply,
            Clean = Result == ProbeResult.Reply ? reply : default
        };
    }

    // Called once, after recovery, notices and exit accounting. No retries or fallback log.
    internal bool Publish(string? path = null, long? now = null)
    {
        try
        {
            if (!Answered && Failures is not (1 or 3) && !ActionTaken) return false;
            path ??= HealthEvidence.DefaultPath;
            if (Answered && !File.Exists(path)) return false;
            long time = now ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if ((At == 0 ? StartedAt : At) < time - HealthRecord.Lifetime) return false;
            var prior = HealthRecord.Load(path, time);
            var next = Update(prior);
            if (next == prior || !next.Valid(time)) return false;

            var bytes = next.Encode();
            var temp = path + ".tmp";
            File.Delete(temp);
            using (var stream = new FileInfo(temp).Create(FileMode.CreateNew, FileSystemRights.Write,
                FileShare.None, HealthRecord.Size, FileOptions.None, HealthNoticeFile.Access()))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            File.Move(temp, path, true);
            return true;
        }
        catch { return false; }
    }
}
