using System.Runtime.CompilerServices;
using WinAutoTask.Windows;

namespace WinAutoTask.Agent;

// Failed and slow power requests go to the tray log, which already limits repeats and size.
static class DisplayDiagnostics
{
    [ModuleInitializer]
    internal static void Attach() => Screens.Diagnostic = AgentLog.Note;
}
