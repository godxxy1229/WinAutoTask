using System.Windows.Controls;
using WinAutoTask.Desktop;

namespace WinAutoTask.UiChecks;

partial class Program
{
    static void CheckStorageText(MainWindow w)
    {
        if (!w.InstallInfo.Text.Contains(InstallationFiles.RuntimeText) ||
            InstallationFiles.IsBundled(@"C:\app\", @"c:\APP\core.dll", @"C:\app\desktop.dll") != true ||
            InstallationFiles.IsBundled(@"C:\app", @"C:\app2\core.dll", @"C:\shared\desktop.dll") != false ||
            InstallationFiles.IsBundled(@"C:\app", @"C:\app\core.dll", @"C:\shared\desktop.dll") != null ||
            InstallationFiles.IsBundled(@"C:\app", "", "") != null)
            throw new Exception("Incorrect loaded runtime identification");
        string[] labels = [
            InstallationFiles.StorageText(null, "LZX"), InstallationFiles.StorageText("LZX", "none"),
            InstallationFiles.StorageText("none", "none"), InstallationFiles.StorageText("LZX", "LZX"),
            InstallationFiles.StorageText("XPRESS4K", "XPRESS4K")
        ];
        if (labels.Distinct().Count() != 5 || labels[0].Contains("LZX") || !labels[3].Contains("LZX") ||
            !korean && labels.Any(label => Hangul(label))) throw new Exception("Ambiguous runtime compression");
    }

    static async Task CheckPastHealth(MainWindow w)
    {
        var previous = w.NavBar.Children.OfType<RadioButton>().First(b => b.IsChecked == true);
        int reads = 0;
        try
        {
            w.ReadEvidence = () => ++reads == 1 ? ["past-only", "12:45:30"] : [];
            ((RadioButton)w.NavBar.Children[4]).IsChecked = true;
            if (reads != 0) throw new Exception("Read health history while collapsed");
            w.HealthHistory.IsExpanded = true;
            await Until(() => w.HealthHistoryDetail.Text.Contains("past-only"), 2000, "Missing health history");
            if (reads != 1 || w.ModeDetail.Text.Contains("past-only") || w.ModeText.Text.Contains("past-only"))
                throw new Exception("Past event was used as live status");
            Press(w, "RefreshDiagnostics");
            var empty = w.HealthHistoryDetail.Text;
            if (reads != 2 || empty.Length == 0 || empty.Contains("past-only") || !korean && Hangul(empty))
                throw new Exception("Stale or untranslated health history");
            w.HealthHistory.IsExpanded = false;
            await Until(() => w.RefreshDiagnostics.IsEnabled, 6000, "Cannot refresh diagnostics");
            Press(w, "RefreshDiagnostics");
            if (reads != 2) throw new Exception("Refreshing diagnostics read collapsed history");
            w.HealthHistory.IsExpanded = true;
            if (reads != 3) throw new Exception("Opening past records did not recheck the file");
            await Until(() => w.RefreshDiagnostics.IsEnabled, 6000, "Diagnostics refresh did not finish");
        }
        finally
        {
            w.HealthHistory.IsExpanded = false;
            w.ReadEvidence = null;
            previous.IsChecked = true;
        }
    }
}
