using System.Diagnostics;

namespace WinAutoTask.Setup;

/// <summary>Closes WinAutoTask programs started from the installation folder so their files can be replaced.</summary>
public static class RunningPrograms
{
    public static void Close(SetupLayout layout, TimeSpan grace)
    {
        foreach (var file in SetupLayout.ProgramNames.Where(n => !n.StartsWith("WinAutoTask.Service", StringComparison.Ordinal)))
        {
            foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(file)))
            {
                using (process)
                {
                    string? path;
                    try { path = process.MainModule?.FileName; }
                    catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { continue; }
                    if (!SetupLayout.SamePath(path, Path.Combine(layout.AppDirectory, file))) continue;
                    try
                    {
                        if (process.CloseMainWindow() && process.WaitForExit((int)grace.TotalMilliseconds)) continue;
                        process.Kill();
                        process.WaitForExit((int)grace.TotalMilliseconds);
                    }
                    catch (InvalidOperationException) { }
                }
            }
        }
    }
}
