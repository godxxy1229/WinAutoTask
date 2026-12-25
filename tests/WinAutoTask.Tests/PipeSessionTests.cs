using System.Diagnostics;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public class PipeSessionTests
{
    [Fact]
    public void DirectLookupMatchesProcessAndRejectsMissingClient()
    {
        using var current = Process.GetCurrentProcess();
        Assert.True(PipeHost.TrySession(current.Id, out var session));
        Assert.Equal(current.SessionId, session);
        Assert.False(PipeHost.TrySession(0, out session));
        Assert.Equal(-1, session);
        Assert.False(PipeHost.TrySession(int.MaxValue, out session));
        Assert.Equal(-1, session);
    }
}
