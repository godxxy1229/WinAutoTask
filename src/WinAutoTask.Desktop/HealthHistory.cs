using System.Windows;
using WinAutoTask.Windows;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

public partial class MainWindow
{
    internal Func<string[]>? ReadEvidence { get; set; }
    bool loadingEvidence;

    void HealthHistoryVisibility(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is true && HealthHistory.IsExpanded) RefreshEvidence();
    }

    void ReadHealthHistory(object sender, RoutedEventArgs args) => RefreshEvidence();

    // Read the fixed-size historical sample on demand, even when the engine
    // is offline. It never supplies the live service or automation status.
    async void RefreshEvidence()
    {
        if (loadingEvidence) return;
        loadingEvidence = true;
        try
        {
            HealthHistoryDetail.Text = T("점검 기록 확인 중");
            var lines = Testing && ReadEvidence is { } read ? read() :
                demo || Testing ? [] : await Task.Run(() => HealthEvidence.Summary(DateTimeOffset.Now));
            if (!CanRefresh) return;
            HealthHistoryDetail.Text = lines.Length > 0 ? string.Join("\n\n", lines) :
                T("확인할 수 있는 최근 장애 기록이 없습니다. 기록이 없는 동안에도 문제가 있었을 수 있습니다.");
        }
        finally { loadingEvidence = false; }
    }
}
