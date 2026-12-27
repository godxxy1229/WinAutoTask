using System.Text.Json;

namespace WinAutoTask.Setup;

internal enum ServiceStart : uint { Automatic = 2, Manual = 3, Disabled = 4 }
internal enum RegistrationStep { RestorePolicy, Start, TasksOnly }

// Only NONE and RESTART. Setup never imports a command line or a reboot action from disk.
internal readonly record struct RecoveryAction(bool Restart, uint Delay);

// Even the old service restored by rollback appends "start" to service.log and rewrites
// failures on startup. A clean stop removes "running", but leaves both changes in place.
// Compare for equality, not ordering: the clock can go back, and the log can rotate.
internal sealed record StartupStamp(long HistoryWrite, long LogWrite, long LogBytes)
{
    internal static StartupStamp? Read(SetupLayout layout)
    {
        try
        {
            var history = new FileInfo(Path.Combine(layout.DataDirectory, "failures"));
            var log = new FileInfo(Path.Combine(layout.DataDirectory, "service.log"));
            if (Directory.Exists(history.FullName) || Directory.Exists(log.FullName)) return null;
            return new(history.LastWriteTimeUtc.Ticks, log.LastWriteTimeUtc.Ticks, log.Exists ? log.Length : 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}

internal sealed record ServicePolicy(ServiceStart Start, bool WasRunning, uint ResetSeconds,
    bool OnNonCrash, RecoveryAction[] Actions)
{
    // Only the registration marker can advance past RestorePolicy. A backup always contains
    // the state from before setup, even when it follows a failed registration recovery.
    public RegistrationStep Step { get; init; }
    public StartupStamp? BeforeStart { get; init; }
    public string? Attempt { get; init; }
    // A missing stamp while restoring is not evidence that preparation just began.
    public bool Restoring { get; init; }
    public bool ReviewStop { get; init; }

    // Older backups record service presence only. Their rollback always started the previous service.
    internal static ServicePolicy Default(bool running = true) => new(ServiceStart.Automatic, running,
        (uint)SetupLayout.RecoveryReset.TotalSeconds, true,
        SetupLayout.RecoveryDelays.Select(d => new RecoveryAction(true, (uint)d.TotalMilliseconds)).ToArray());

    internal bool ShouldStart => WasRunning && Start != ServiceStart.Disabled && !ReviewStop;

    internal bool SameRecovery(ServicePolicy other) => ResetSeconds == other.ResetSeconds &&
        OnNonCrash == other.OnNonCrash && Actions.AsSpan().SequenceEqual(other.Actions);

    // Outside Data (which rollback replaces) and the timestamped backups (which older helpers prune).
    // This also covers the interval before a backup exists and recovery after the pending marker is cleared.
    internal static string PathIn(string directory) => Path.Combine(directory, "setup-service");

    internal void Save(string directory)
    {
        string file = PathIn(directory);
        SetupBackup.WriteThrough(file + ".tmp", JsonSerializer.Serialize(this));
        File.Move(file + ".tmp", file, true);
    }

    internal static ServicePolicy? Read(string directory)
    {
        try
        {
            using var file = File.OpenRead(PathIn(directory));
            if (file.Length <= 65536 && JsonSerializer.Deserialize<ServicePolicy>(file, Options) is { Actions: { Length: <= 1024 } } policy
                && Enum.IsDefined(policy.Start) && Enum.IsDefined(policy.Step)) return policy;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (JsonException) { }
        throw new SetupReviewException("The saved service policy is invalid.");
    }

    static readonly JsonSerializerOptions Options = new() { RespectRequiredConstructorParameters = true };
}
