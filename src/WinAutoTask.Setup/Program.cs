using System.Security.Principal;

namespace WinAutoTask.Setup;

public static class Program
{
    public const int Success = 0;
    public const int UsageError = 1;
    public const int NeedsReview = 2;
    public const int Failed = 3;
    public const int NotElevated = 4;
    public const int NewerInstalled = 5;

    public static int Main(string[] args)
    {
        var command = SetupCommand.Parse(args);
        if (command == null)
        {
            Console.Error.WriteLine(SetupCommand.Usage);
            return UsageError;
        }
        var layout = SetupLayout.Machine();
        var log = new SetupLog(layout);
        if (!Environment.Is64BitOperatingSystem || !Environment.Is64BitProcess || !IsAdministrator())
        {
            log.Write("Run as an administrator in a 64-bit process.");
            return NotElevated;
        }
        try
        {
            log.Write("Setup step: " + command.Verb);
            new SetupWorkflow(layout, log).Run(command);
            return Success;
        }
        catch (SetupReviewException e)
        {
            log.Write("Needs review: " + e.Message);
            return NeedsReview;
        }
        catch (SetupDowngradeException e)
        {
            log.Write("Nothing was changed. " + e.Message);
            return NewerInstalled;
        }
        catch (Exception e)
        {
            log.Write("Failed: " + e.GetType().Name + ": " + e.Message);
            return Failed;
        }
        finally
        {
            log.Flush();
        }
    }

    static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}
