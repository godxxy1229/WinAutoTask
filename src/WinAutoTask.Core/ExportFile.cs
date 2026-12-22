using System.Text;

namespace WinAutoTask.Core;

/// <summary>
/// Writes a complete file beside the target and renames it into place. A full disk, a crash or a locked target
/// leaves the previous file unchanged.
/// </summary>
public static class ExportFile
{
    public static async Task WriteAsync(string path, string text)
    {
        string target = Path.GetFullPath(path);
        // The same directory keeps the rename on one volume, where it is atomic.
        string temp = Path.Combine(Path.GetDirectoryName(target) ?? throw new IOException(), "wat-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(new UTF8Encoding(false).GetBytes(text));
                stream.Flush(true);
            }
            // Preserve an existing file's access rules. A concurrent creator wins
            // the race when the target did not exist at the time of the check.
            if (File.Exists(target)) File.Replace(temp, target, null);
            else File.Move(temp, target);
        }
        finally
        {
            // Cleanup must not hide the original error. After a successful rename there is nothing to delete.
            try { File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
