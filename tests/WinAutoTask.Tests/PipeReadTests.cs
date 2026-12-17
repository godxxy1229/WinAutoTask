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
        async Task<Response> Call(Operation operation)
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeAccessRights.ReadWrite |
                PipeAccessRights.Synchronize, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
            await pipe.ConnectAsync(timeout.Token);
            await Transport.WriteAsync(pipe, new Request(operation), timeout.Token);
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
            if (!view.CanEdit) Assert.NotNull((await Call(Operation.Resume)).Error);
            Assert.True(db.Current.Paused);
        }
        finally { timeout.Cancel(); await listening.WaitAsync(TimeSpan.FromSeconds(6)); }
    }
}
