using System.IO.Pipes;
using System.Security.Principal;
using WinAutoTask.Core;
using WinAutoTask.Service;
using WinAutoTask.Windows;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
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
