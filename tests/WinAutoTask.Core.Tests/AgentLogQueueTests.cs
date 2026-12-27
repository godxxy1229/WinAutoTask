using System.Globalization;
using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public class AgentLogQueueTests
{
    static readonly DateTimeOffset Start = new(2026, 12, 26, 9, 0, 0, TimeSpan.FromHours(9));
    static readonly string[] Both = ["pulse-failed", "watch-failed", "pulse-recovered", "watch-recovered"];
    static string Line(string code, int seconds = 0) =>
        Start.AddSeconds(seconds).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) + " " + code + Environment.NewLine;

    sealed class Recorder
    {
        public readonly AgentLogQueue Log;
        public readonly List<string> Lines = [];
        public Action<int>? DuringWrite, AfterWrite;
        public int Scheduled, Attempts;
        Action? run;

        public Recorder()
        {
            Log = new(line =>
            {
                Attempts++;
                DuringWrite?.Invoke(Attempts);
                Lines.Add(line);
                AfterWrite?.Invoke(Attempts);
            }, worker =>
            {
                Scheduled++;
                run = worker;
                return true;
            });
        }

        public void Drain()
        {
            var worker = Assert.IsType<Action>(run);
            run = null;
            worker();
        }
    }

    [Fact]
    public void NotesUseMonotonicThrottleAndOnlyShortCodesReachDisk()
    {
        var r = new Recorder();
        const string code = "display-one:failed:5:1.3s";
        r.Log.Post(code, Start, 0);
        r.Log.Post(code, Start.AddDays(1), 299_999);
        r.Log.Post(code, Start.AddSeconds(-1), 300_000);
        r.Log.Post("open-failed:\r\nprivate text", Start);
        r.Log.Post(@"C:\Private\file.txt", Start);
        r.Log.Post(new string('a', 1024), Start);
        r.Log.Post("pulse-failed:read-timeout", Start);
        r.Log.Post("pulse-failed:read-timeout", Start);
        Assert.Empty(r.Lines);
        r.Drain();
        Assert.Equal([Line(code), Line(code, -1), Line("unknown"), Line("unknown"), Line(new string('a', 96)),
            Line("pulse-failed:read-timeout"), Line("pulse-failed:read-timeout")], r.Lines);
        Assert.Equal(1, r.Scheduled);
    }

    [Theory]
    [InlineData(16)]   // Both links recover after a long outage.
    [InlineData(26)]   // Only Pulse flaps.
    [InlineData(52)]   // Both links flap.
    [InlineData(256)]
    [InlineData(1024)]
    public void StalledFirstWriteKeepsEightWaitingAndLastOfEachTransition(int total)
    {
        var r = new Recorder();
        string Kind(int i) => total switch
        {
            16 => i switch { 2 => Both[1], 15 => Both[2], 16 => Both[3], _ => Both[0] },
            26 => i % 2 == 1 ? Both[0] : Both[2],
            _ => Both[(i - 1) % 4]
        };
        string Code(int i) => $"{Kind(i)}:id-{i}";
        void Send(int i) => r.Log.Post(Code(i), Start.AddSeconds(-i));
        r.DuringWrite = n =>
        {
            if (n == 1)
                for (int i = 2; i <= total; i++) Send(i);
        };
        Send(1);
        r.Drain();

        var expected = Enumerable.Range(1, 9).Select(i => Line(Code(i), -i)).ToList();
        var groups = Enumerable.Range(10, total - 9).GroupBy(Kind).OrderBy(g => g.Last());
        foreach (var group in groups)
            expected.Add(Line($"log-overflow:total-{group.Count()}:last:{Code(group.Last())}", -group.Last()));
        Assert.Equal(expected, r.Lines);
        Assert.Equal(1, r.Scheduled);
    }

    [Fact]
    public void PartialDrainCannotLetNewEventsPassOlderSamples()
    {
        var r = new Recorder();
        r.DuringWrite = n =>
        {
            if (n == 1)
            {
                for (int i = 2; i <= 9; i++) r.Log.Post($"raw-{i}", Start);
                foreach (var kind in Both) r.Log.Post($"{kind}:first", Start);
            }
            if (n == 4) r.Log.Post("pulse-recovered:again", Start);
            if (n == 10) // The first overflow sample is in flight.
            {
                for (int i = 1; i <= 3; i++)
                    foreach (var kind in Both) r.Log.Post($"{kind}:{i}", Start);
            }
        };
        r.Log.Post("raw-1", Start);
        r.Drain();
        Assert.Equal(Enumerable.Range(1, 9).Select(i => Line($"raw-{i}")), r.Lines.Take(9));
        Assert.Equal([Line("log-overflow:total-1:last:pulse-failed:first"),
            Line("log-overflow:total-3:last:pulse-failed:3"), Line("log-overflow:total-4:last:watch-failed:3"),
            Line("log-overflow:total-5:last:pulse-recovered:3"), Line("log-overflow:total-4:last:watch-recovered:3")],
            r.Lines.Skip(9));
        Assert.Equal(1, r.Scheduled);
    }

    [Fact]
    public void ManyDistinctNotesShareOneCounterAndCannotReplaceLinkSamples()
    {
        var r = new Recorder();
        for (int i = 0; i < 8; i++) r.Log.Post("raw", Start);
        foreach (string kind in Both) r.Log.Post(kind + ":one", Start);
        for (int i = 0; i < 4096; i++) r.Log.Post($"job-failed:{i}", Start, i);
        r.Log.Post("pulse-failed:note", Start, 5000);
        r.Log.Post("pulse-failed:two", Start);
        r.Drain();
        Assert.Equal([Line("log-overflow:total-1:last:watch-failed:one"),
            Line("log-overflow:total-1:last:pulse-recovered:one"), Line("log-overflow:total-1:last:watch-recovered:one"),
            Line("log-overflow:notes:total-4097"), Line("log-overflow:total-2:last:pulse-failed:two")],
            r.Lines.Skip(8));
        Assert.Equal(1, r.Scheduled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedAppendIsUnconfirmedWithoutReplayingTheSample(bool reachedDisk)
    {
        var r = new Recorder();
        static void Fail(int attempt)
        {
            if (attempt == 9) throw new IOException("private text");
        }
        if (reachedDisk) r.AfterWrite = Fail;
        else r.DuringWrite = Fail;
        for (int i = 0; i < 8; i++) r.Log.Post("raw", Start);
        for (int i = 0; i < 3; i++) r.Log.Post("pulse-recovered:sample", Start);
        r.Log.Post("watch-failed:error", Start);
        r.Drain();
        r.Log.Post("watch-recovered:later", Start);
        r.Drain();
        Assert.Equal(11, r.Attempts);
        Assert.Equal(2, r.Scheduled);
        Assert.Equal(reachedDisk ? 11 : 10, r.Lines.Count);
        if (reachedDisk) Assert.Equal(Line("log-overflow:total-3:last:pulse-recovered:sample"), r.Lines[8]);
        Assert.Equal(Line("log-previous-unconfirmed:total-3") + Line("log-overflow:total-1:last:watch-failed:error"), r.Lines[^2]);
        Assert.Equal(Line("watch-recovered:later"), r.Lines[^1]);
    }

    [Fact]
    public void LastWriteFailuresCarryOverToTheNextWorkerOnce()
    {
        var r = new Recorder();
        r.DuringWrite = n =>
        {
            if (n == 1) throw new UnauthorizedAccessException("private text");
            if (n == 2) throw new InvalidOperationException("private text");
        };
        r.Log.Post("first", Start);
        r.Drain();
        r.Log.Post("second", Start);
        r.Drain();
        r.Log.Post("third", Start);
        r.Log.Post("fourth", Start);
        r.Drain();
        Assert.Equal(3, r.Scheduled);
        Assert.Equal(4, r.Attempts);
        Assert.Equal([Line("log-previous-unconfirmed:total-2") + Line("third"), Line("fourth")], r.Lines);
    }

    [Fact]
    public void DispatchFailureReleasesOwnershipEvenWhenTheNextNoteIsThrottled()
    {
        int attempts = 0;
        List<string> lines = [];
        Action? run = null;
        var log = new AgentLogQueue(lines.Add, worker =>
        {
            if (++attempts == 1) return false;
            if (attempts == 2) throw new InvalidOperationException();
            run = worker;
            return true;
        });
        for (int i = 0; i < 4; i++) log.Post("first", Start, i);
        Assert.Empty(lines);
        Assert.Equal(3, attempts);
        Assert.IsType<Action>(run)();
        log.Post("first", Start, 5);
        Assert.Equal(3, attempts);
        log.Post("second", Start, 6);
        Assert.Equal(4, attempts);
        Assert.IsType<Action>(run)();
        Assert.Equal([Line("first"), Line("second")], lines);
    }

    [Fact]
    public async Task BlockedWorkerDoesNotBlockOtherProducersOrAllowConcurrentWrites()
    {
        var timeout = TimeSpan.FromSeconds(30);
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int writers = 0, overlap = 0;
        List<string> lines = [];
        var log = new AgentLogQueue(line =>
        {
            if (Interlocked.Increment(ref writers) > 1) Interlocked.Exchange(ref overlap, 1);
            if (line == Line("first"))
            {
                started.TrySetResult();
                if (!release.Wait(timeout)) complete.TrySetException(new TimeoutException());
            }
            lock (lines) lines.Add(line);
            Interlocked.Decrement(ref writers);
            if (line.Contains("watch-recovered:end", StringComparison.Ordinal)) complete.TrySetResult();
        });
        log.Post("first", Start);
        try
        {
            await started.Task.WaitAsync(timeout);
            await Task.WhenAll(Enumerable.Range(0, 4).Select(id => Task.Run(() =>
            {
                for (int i = 0; i < 256; i++) log.Post($"pulse-failed:{id}:{i}", Start);
            }))).WaitAsync(timeout);
            log.Post("watch-recovered:end", Start);
            lock (lines) Assert.Empty(lines);
        }
        finally { release.Set(); }
        await complete.Task.WaitAsync(timeout);
        Assert.Equal(0, overlap);
        Assert.Equal(11, lines.Count);
        Assert.Equal(Line("first"), lines[0]);
        Assert.Contains("log-overflow:total-1016:last:pulse-failed:", lines[9]);
        Assert.Equal(Line("log-overflow:total-1:last:watch-recovered:end"), lines[10]);
    }
}
