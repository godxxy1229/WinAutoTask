namespace WinAutoTask.Setup;

/// <summary>Writes to standard output (captured by the installer log) and, once the data folder is trusted, to setup.log.</summary>
public sealed class SetupLog(SetupLayout layout)
{
    readonly List<string> lines = [];

    public bool FileReady { get; set; }

    public void Write(string message)
    {
        var line = DateTime.UtcNow.ToString("u", System.Globalization.CultureInfo.InvariantCulture) + " " + message;
        Console.WriteLine(line);
        lines.Add(line);
    }

    public void Flush()
    {
        if (!FileReady || lines.Count == 0) return;
        try
        {
            if (File.Exists(layout.LogFile) && File.GetAttributes(layout.LogFile).HasFlag(FileAttributes.ReparsePoint)) return;
            File.AppendAllLines(layout.LogFile, lines);
            lines.Clear();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
