using WinAutoTask.Setup;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class CompressionTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("wat-compress-");
    readonly string src, dst;
    public CompressionTests()
    {
        src = root.CreateSubdirectory("package").FullName;
        dst = root.CreateSubdirectory("app").FullName;
        foreach (string file in new[] { "fixture.dll", "fixture.exe", "guide.md" })
            File.WriteAllBytes(Path.Combine(src, file), new byte[128 * 1024]);
        SetupBackup.CopyTree(src, dst);
        File.WriteAllBytes(Path.Combine(dst, "unins000.exe"), new byte[8192]);
    }
    public void Dispose() => root.Delete(true);

    [Fact]
    public void OnlyFixedModesAreAccepted()
    {
        Assert.Null(SetupCommand.Parse(["compact", "auto"]));
        Assert.Null(SetupCommand.Parse(["compact", "lzx", @"C:\Windows"]));
        Assert.Equal(PayloadCompression.Mode.Lzx, SetupCommand.Parse(["compact", "lzx"])!.Storage);
        Assert.Equal(PayloadCompression.Mode.Xpress4K, SetupCommand.Parse(["compact", "xpress4k"])!.Storage);
    }

    [Fact]
    public void OptionalCompressionIsRestrictedToPackageBinaries()
    {
        var result = PayloadCompression.Apply(src, dst, PayloadCompression.Mode.Lzx, (file, mode) =>
        {
            Assert.Equal(PayloadCompression.Mode.Lzx, mode);
            Assert.StartsWith("fixture.", Path.GetFileName(file));
            throw new IOException("Provider unavailable");
        });
        Assert.Equal(3, result.Verified);
        Assert.Equal(0, result.Packed);
        Assert.Equal(2, result.Skipped);
        Assert.Equal(2, PayloadCompression.Apply(src, dst, PayloadCompression.Mode.Lzx, null).Skipped);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnyContentMismatchIsFatal(bool before)
    {
        if (before) File.AppendAllText(Path.Combine(dst, "guide.md"), "modified");
        Assert.Throws<InvalidDataException>(() => PayloadCompression.Apply(src, dst, PayloadCompression.Mode.Lzx, (path, _) =>
        {
            if (!before) File.AppendAllText(path, "modified");
            return -1;
        }));
    }

    [Theory]
    [InlineData("lzx")]
    [InlineData("xpress4k")]
    public void RollbackRestoresCompressionAndContents(string algorithm)
    {
        if (new DriveInfo(Path.GetPathRoot(dst)!).DriveFormat != "NTFS") return;
        var layout = new SetupLayout(dst, root.CreateSubdirectory("data").FullName);
        var mode = SetupCommand.Parse(["compact", algorithm])!.Storage!.Value;
        string core = Path.Combine(dst, "System.Private.CoreLib.dll");
        var content = new byte[256 * 1024];
        File.WriteAllBytes(core, content);
        Assert.Equal(0, PayloadCompression.Compress(core, mode));
        SetupBackup.Create(layout, true, DateTime.UtcNow);
        var pending = SetupBackup.Pending(layout)!;
        Assert.True(pending.HadService);
        pending.Restore(layout);
        Assert.Equal(mode, PayloadCompression.InstalledMode(dst));
        Assert.Equal(content, File.ReadAllBytes(core));
    }

    [Theory]
    [InlineData("lzx")]
    [InlineData("xpress4k")]
    public void NativeRoundTripOnNtfs(string algorithm)
    {
        if (new DriveInfo(Path.GetPathRoot(dst)!).DriveFormat != "NTFS") return;
        var mode = SetupCommand.Parse(["compact", algorithm])!.Storage!.Value;
        var result = PayloadCompression.Apply(src, dst, mode, PayloadCompression.Compress);
        Assert.True(result.Packed == 2, $"Compression result 0x{result.FirstError:X8}");
        FolderSecurity.RejectLinksInside(dst);
        string backup = root.CreateSubdirectory("backup").FullName;
        SetupBackup.CopyTree(dst, backup);
        Assert.Equal(3, PayloadCompression.Apply(src, backup, mode, null).Verified);
    }
}
