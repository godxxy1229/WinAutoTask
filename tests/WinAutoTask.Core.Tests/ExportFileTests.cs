using System.Text;
using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class ExportFileTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("wat-export-").FullName;
    public void Dispose() => Directory.Delete(folder, true);

    [Fact]
    public async Task ReplacesTheWholeFileAndLeavesNoTemporaryCopy()
    {
        var path = Path.Combine(folder, "schedules.json");
        const string text = "{\"이름\":1}";
        await File.WriteAllTextAsync(path, new string('x', 9000));
        await ExportFile.WriteAsync(path, text);
        // UTF-8 without a byte order mark, as before.
        Assert.Equal(new UTF8Encoding(false).GetBytes(text), await File.ReadAllBytesAsync(path));
        Assert.Equal(path, Assert.Single(Directory.GetFileSystemEntries(folder)));
    }

    [Fact]
    public async Task AFailedReplacementKeepsThePreviousFile()
    {
        // A folder with the target name refuses the rename on every platform.
        var blocked = Path.Combine(folder, "blocked.json");
        Directory.CreateDirectory(blocked);
        await Assert.ThrowsAnyAsync<Exception>(() => ExportFile.WriteAsync(blocked, "new"));
        Assert.Equal(blocked, Assert.Single(Directory.GetFileSystemEntries(folder)));
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(folder, "open.json");
        await File.WriteAllTextAsync(path, "old");
        await using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAnyAsync<Exception>(() => ExportFile.WriteAsync(path, "new"));
        Assert.Equal("old", await File.ReadAllTextAsync(path));
        Assert.Equal(2, Directory.GetFileSystemEntries(folder).Length);
    }
}
