using Microsoft.Data.Sqlite;
using WinAutoTask.Core;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Theory]
    [InlineData(Operation.Resume)]
    [InlineData(Operation.Save)]
    public async Task PostCommitBusyReportsSavedStateAndNeverReplaysBlockedSlots(Operation operation)
    {
        Open(false);
        bool resume = operation == Operation.Resume;
        var atRelease = Display;
        var duringWait = Display with { Id = Guid.NewGuid(), Time = new(9, 0, 1) };
        var future = Display with { Id = Guid.NewGuid(), Time = new(9, 0, 30) };
        if (resume) Assert.Null(Send(Operation.Save, [atRelease, duringWait, future]).Error);
        else Assert.Null(Send(Operation.Resume).Error);
        await engine.DisposeAsync();

        var request = new Request(operation)
        {
            Version = db.Current.Version,
            Rules = resume ? null : [duringWait, future]
        };
        BusyStore? writer = null;
        long Sample()
        {
            // The first uptime sample after publication precedes the pause ledger
            // on Resume and the cursor on Save. Only those later writes hit BUSY.
            if (writer == null && db.Current.Version > request.Version)
            {
                writer = new BusyStore(folder);
                AdvanceWithoutTick(1000);
            }
            return Uptime();
        }
        engine = new(db, false, new SandboxRegistrar(), clock, Sample,
            (_, _) => { Interlocked.Increment(ref calls); return Task.FromResult(Result.Ok("fake")); },
            awake: () => active);
        Response Submit() => Json.Read<Response>(Json.Write(engine.Handle(Json.Read<Request>(Json.Write(request)), op)));

        Response reply;
        try
        {
            Assert.Empty(Pulse().Jobs!);
            reply = Submit();
            Assert.NotNull(writer);
            Assert.Contains("저장됐", reply.Error);
            Assert.Contains("다시 요청하지 말고", reply.Error);
            if (resume) Assert.Contains("예약이 실행될 수 있습니다", reply.Error);
            Assert.Equal("Recovering", engine.Status().Mode);
            Assert.False(db.Current.Paused);
            Assert.Equal(request.Version + 1, db.Current.Version);
            Assert.Equal(reply, Submit());
            Assert.Empty(Pulse().Jobs!);
        }
        finally { writer?.Dispose(); }

        Step(1250);
        Assert.Equal("Normal", engine.Status().Mode);
        Assert.Empty(Pulse().Jobs!);
        Assert.Equal(reply, Submit());
        Assert.Equal(request.Version + 1, db.Current.Version);
        if (resume) Assert.Equal("전체 일시 중지", Only(atRelease).Reason);
        Assert.Equal("저장소 사용 중", Only(duringWait).Reason);
        Assert.All(Read().History, e => { Assert.Equal(Outcome.Skipped, e.Status); Assert.False(e.Sent); });

        AdvanceWithoutTick(28_750);
        Assert.Empty(Pulse().Jobs!);
        engine.Tick();
        var job = Assert.Single(Pulse().Jobs!);
        Assert.Equal(future.Id, job.ScheduleId);
        Answer(job);
        Assert.Empty(Pulse().Jobs!);
        Assert.Equal(resume ? 3 : 2, Read().History.Length);
        Assert.True(Only(future).Sent);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void PreCommitBusyLeavesResumeUncommittedAndUncached()
    {
        var request = new Request(Operation.Resume) { Version = db.Current.Version };
        using (new BusyStore(folder))
        {
            var busy = Assert.Throws<SqliteException>(() => engine.Handle(request, op));
            Assert.Equal(5, busy.SqliteErrorCode);
            engine.StorageError(busy);
        }
        Step(200);
        Assert.True(db.Current.Paused);
        Assert.Equal(request.Version, db.Current.Version);
        Assert.Null(engine.Handle(request, op).Error);
        Assert.False(db.Current.Paused);
        Assert.Equal(request.Version + 1, db.Current.Version);
    }
}
