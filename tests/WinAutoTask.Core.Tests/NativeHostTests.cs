using System.Runtime.InteropServices;
using Xunit;

namespace WinAutoTask.Tests;

// The workflow also checks runner.arch. A native OS alone doesn't rule out an emulated test host.
public sealed class NativeHostTests
{
    [Fact]
    public void TestProcessMatchesTarget()
    {
        if (Environment.GetEnvironmentVariable("WAT_NATIVE_ARCH") is not { Length: > 0 } target) return;
        var expected = Enum.Parse<Architecture>(target, ignoreCase: true);
        Assert.Equal(expected, RuntimeInformation.OSArchitecture);
        Assert.Equal(expected, RuntimeInformation.ProcessArchitecture);
        Assert.Equal(8, IntPtr.Size);
    }
}
