using System.IO.Pipes;
using System.Security.Principal;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class PipeIdentityTests
{
    [Fact]
    public async Task IdentificationTokenCanBeCheckedAfterLeavingClientContext()
    {
        using var local = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(local);
        var expected = local.IsSystem || principal.IsInRole(WindowsBuiltInRole.Administrator) ||
            OperatorAccess.ReadMembers("WinAutoTask Operators", sid => sid == local.User || principal.IsInRole(sid));

        // Match the exact access flags and impersonation level of Desktop and Agent.
        var name = "WinAutoTask.Tests." + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 8192, 8192);
        using var client = new NamedPipeClientStream(".", name,
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification, HandleInheritability.None);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var connected = server.WaitForConnectionAsync(limit.Token);
        await client.ConnectAsync(limit.Token);
        await connected;
        await client.WriteAsync(new byte[1], limit.Token);
        await server.ReadExactlyAsync(new byte[1], limit.Token);
        using var peer = PipeHost.CaptureClient(server);
        Assert.Equal(TokenImpersonationLevel.Identification, peer.ImpersonationLevel);
        Assert.Equal(local.User, peer.User);
        Assert.Null(WindowsIdentity.GetCurrent(ifImpersonating: true));
        Assert.Equal(expected, PipeHost.IsOperator(peer));
    }
}
