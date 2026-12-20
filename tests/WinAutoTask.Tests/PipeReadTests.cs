using System.IO.Pipes;
using System.Security.Principal;
using WinAutoTask.Core;
using WinAutoTask.Service;
using WinAutoTask.Windows;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    sealed class DelayedFrame : MemoryStream
    {
        internal readonly TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            if (buffer.Length > 4)
            {
                Waiting.TrySetResult();
                await Release.Task.WaitAsync(ct);
            }
            await base.WriteAsync(buffer, ct);
        }
    }

    [Fact]
    public async Task LongSnapshotsStayIsolatedAcrossOverlappingWritesCancelsAndShortReads()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var view = Read();
        var rules = Enumerable.Range(0, 256).Select(i => r with { Name = $"날짜 {i}", Id = Guid.NewGuid(),
            Dates = "2027-01-01,2027-01-02", Action = ActionKind.Notice, Value = new string('x', 128) }).ToArray();
        var full = new Response(View: view with { Data = view.Data with { Rules = rules } });
        using var slow = new DelayedFrame();
        var pending = Transport.WriteAsync(slow, full, timeout.Token);
        await slow.Waiting.Task.WaitAsync(timeout.Token);
        using var fast = new MemoryStream();
        await Transport.WriteAsync(fast, new Response(View: view), timeout.Token);
        slow.Release.SetResult();
        await pending;
        Assert.True(slow.Length > 85000);
        slow.Position = fast.Position = 0;
        Assert.Equal(rules, (await Transport.ReadAsync<Response>(slow, timeout.Token)).View!.Data.Rules);
        Assert.Empty((await Transport.ReadAsync<Response>(fast, timeout.Token)).View!.Data.Rules);
        slow.SetLength(slow.Length - 1);
        slow.Position = 0;
        await Assert.ThrowsAsync<EndOfStreamException>(() => Transport.ReadAsync<Response>(slow, timeout.Token));
        using var interrupted = new DelayedFrame();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var writing = Transport.WriteAsync(interrupted, full, cancel.Token);
        await interrupted.Waiting.Task.WaitAsync(timeout.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing);
        using var final = new MemoryStream();
        await Transport.WriteAsync(final, new Response(View: view), timeout.Token);
        Assert.Equal(fast.ToArray(), final.ToArray());
    }

    [Fact]
    public async Task LiveIdentityPathReturnsStatusToOrdinaryClientsWithoutGrantingAgentAccess()
    {
        // Production identity and framing, disposable queue and store, no live control pipe.
        string name = "WinAutoTask.Tests." + Guid.NewGuid().ToString("N");
        var server = new PipeHost(engine, demo:false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var listening = server.Listen(timeout.Token, () => new NamedPipeServerStream(name,
            PipeDirection.InOut,16,PipeTransmissionMode.Byte,PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,8192,8192));
        async Task<Response> Call(Operation operation, Schedule[]? rules = null)
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeAccessRights.ReadWrite |
                PipeAccessRights.Synchronize, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
            await pipe.ConnectAsync(timeout.Token);
            var request = new Request(operation) { Rules = rules, Version = db.Current.Version };
            await Transport.WriteAsync(pipe, request, timeout.Token);
            return await Transport.ReadAsync<Response>(pipe,timeout.Token);
        }
        try
        {
            using var local = WindowsIdentity.GetCurrent();
            var response = await Call(Operation.Read);
            Assert.Null(response.Error);
            var view = Assert.IsType<Snapshot>(response.View);
            Assert.Equal(PipeHost.IsOperator(local), view.CanEdit);
            Assert.True(view.Data.Paused);
            Assert.Null((await Call(Operation.Health)).Error);
            Assert.NotNull((await Call(Operation.Watch)).Error);
            var schedule = r with { Name = "First schedule", Action = ActionKind.MonitorOff, Enabled = false };
            var saved = await Call(Operation.Save, [schedule]);
            if (view.CanEdit)
            {
                Assert.Null(saved.Error);
                var updated = (await Call(Operation.Read)).View!;
                Assert.Equal(schedule.Id, Assert.Single(updated.Data.Rules).Id);
            }
            else
            {
                Assert.NotNull(saved.Error);
                Assert.Empty(db.Current.Rules);
                Assert.NotNull((await Call(Operation.Resume)).Error);
            }
            Assert.True(db.Current.Paused);
        }
        finally { timeout.Cancel(); await listening.WaitAsync(TimeSpan.FromSeconds(6)); }
    }
}
