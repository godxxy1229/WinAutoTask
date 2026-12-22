using System.ComponentModel;

namespace WinAutoTask.Setup;

/// <summary>
/// The one line per setup run that states how it ended. The installer and unattended deployments read it,
/// so every value is a fixed ASCII word without spaces.
/// </summary>
public sealed record SetupResult(string App, string Service, string Automation, string Before, string Cause)
{
    public override string ToString() => $"Result: app={App} service={Service} automation={Automation} before={Before} cause={Cause}";

    public static string CauseOf(Exception e) => e switch
    {
        SetupReviewException => "review",
        SetupDowngradeException => "downgrade",
        EngineStartException => "engine-start",
        TimeoutException => "stop-timeout",
        InvalidDataException => "file-mismatch",
        UnauthorizedAccessException => "access-denied",
        Win32Exception w => "windows-" + w.NativeErrorCode.ToString(System.Globalization.CultureInfo.InvariantCulture),
        IOException { HResult: unchecked((int)0x80070070) or unchecked((int)0x80070027) } => "disk-full",
        IOException { HResult: unchecked((int)0x80070020) or unchecked((int)0x80070021) } => "file-locked",
        IOException => "file-error",
        _ => "unexpected",
    };
}
