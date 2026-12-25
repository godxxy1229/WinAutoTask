using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using WinAutoTask.Core;
using WinAutoTask.Desktop;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.UiChecks;

partial class Program
{
    // The only file is an isolated export target. All reads and changes use the offscreen hooks.
    static async Task CheckReviewAndRecovery(MainWindow w)
    {
        var now = new DateTimeOffset(new DateTime(2028, 1, 10, 8, 0, 0, DateTimeKind.Local));
        const string screen = "0123456789ABCDEF";
        var target = new Schedule { Start = new(2028, 1, 1), Name = "Lobby", Display = screen, Enabled = true, Time = new(9, 0) };
        var other = new Schedule { Start = target.Start, Name = "Desk", Action = ActionKind.MonitorOn, Time = new(10, 0) };
        var state = new State { Version = 7, Rules = [target, other] };
        var paused = new Snapshot(state, now.AddDays(-1), now, false, true, true, [], [], "device", 0, null);
        var empty = paused with { Data = state with { Rules = [] } };
        var missing = empty with { DataUnavailable = true, Diagnostics = new("Recovering", "저장소 응답 대기",
            300, 310, 0, 0, 0, 0, now.AddDays(-1), ["fixture.db"], 0, true) };
        var current = paused;
        var read = w.ReadService;
        var send = w.SendService;
        var pick = w.PickExportFile;
        var answer = Dialogs.Answer;
        var path = Path.Combine(Path.GetTempPath(), $"wat-review-{Guid.NewGuid():N}.json");
        List<Request> sent = [];
        List<string> replies = [];
        void Page(int index) => ((RadioButton)w.NavBar.Children[index]).IsChecked = true;
        async Task Show(Snapshot snapshot)
        {
            current = snapshot;
            await w.SetSessionLocked(true);
            await w.SetSessionLocked(false);
            w.UpdateLayout();
        }
        w.ReadService = _ => Task.FromResult(new Response(View: current));
        w.SendService = req => { sent.Add(req); return Task.FromResult(new Response()); };
        Dialogs.Answer = text => { replies.Add(text); return false; };
        try
        {
            await Show(paused);
            foreach (string action in new[] { "NextSecondary", "AllRules" })
            {
                Page(1);
                w.SearchOptions.IsChecked = true;
                w.Search.Text = "No match";
                w.RuleFilter.SelectedIndex = 2;
                if (!w.CardEmpty.IsVisible || w.CardEmpty.Text != T("검색 결과가 없습니다.") || !w.ClearFilters.IsTabStop)
                    throw new Exception("No filter recovery action");
                Press(w, "ClearFilters");
                if (w.RuleCards.Items.Count != 2 || w.ClearFilters.IsVisible) throw new Exception("Clear filters failed");
                w.Search.Text = "No match";
                w.RuleFilter.SelectedIndex = 2;
                w.Timeline.IsChecked = true;
                Page(0); Page(1);
                if (w.Search.Text.Length == 0 || w.RuleFilter.SelectedIndex != 2 || w.Timeline.IsChecked != true || !w.ClearFilters.IsVisible)
                    throw new Exception("Tab navigation lost the 24-hour search");
                Page(0);
                Press(w, action);
                if (w.Timeline.IsChecked == true || w.Search.Text != "" || w.RuleFilter.SelectedIndex != 0 ||
                    w.RuleCards.Items.Count != 2 || !w.ListHelp.IsVisible || w.ListHelp.Text != T("전체 {0}건 · 켜짐 {1}건 · 꺼짐 {2}건", 2, 1, 1))
                    throw new Exception(action + " did not show every schedule");
            }
            CheckLanguage(w, "all schedules");
            Capture(w, "review-all");
            Page(0);
            var running = paused with { Data = state with { Paused = false } };
            await Show(running);
            string approval = T("화면 승인 필요");
            var today = Child<Button>(w.Upcoming);
            if (w.NextAction.Tag as string != "screen" || w.NextTime.Text != "—" || w.NextName.Text != approval || w.DelayOff.IsVisible ||
                today is not { IsEnabled: true, IsVisible: true, IsTabStop: true } ||
                !AutomationProperties.GetName(today).Contains(approval) || AutomationProperties.GetHelpText(today) != T("예약 편집"))
                throw new Exception("Home is missing an accessible screen approval link");
            CheckLanguage(w, "screen approval");
            Capture(w, "screen-approval");
            Page(1);
            var card = w.RuleCards.Items.OfType<RuleRow>().Single(r => r.Rule.Id == target.Id);
            if (!card.CardName.Contains(approval) || !card.Toggle.Contains(approval) || card.Next != approval)
                throw new Exception("Card, switch and next time disagree on screen approval");
            w.Timeline.IsChecked = true;
            w.UpdateLayout();
            var row = w.List.Items.OfType<RuleRow>().Single();
            if (row.Status != approval || row.ApprovalRule != target.Id || !row.CardName.Contains(approval) ||
                !AutomationProperties.GetName(w.Track.Children.OfType<Button>().Single()).Contains(approval))
                throw new Exception("Timeline did not announce the held screen");
            var approved = running with { Data = running.Data with { VerifiedDisplays = [DisplayTargets.Approval(screen)] } };
            await Show(approved);
            if (w.List.Items.OfType<RuleRow>().Single().Status != T("대기") || w.NextTime.Text != "09:00" ||
                w.NextStepCard.Visibility == Visibility.Visible || w.Upcoming.Items.OfType<ShortRow>().Single().ApprovalRule != null)
                throw new Exception("Screen approval did not clear the block");
            w.CardsMode.IsChecked = true;
            if (card.CardName.Contains(approval)) throw new Exception("Approval warning remained in the card");
            var reader = new Dashboard(running with { CanEdit = false });
            if (reader.Today.Single().ApprovalRule != null || reader.Filter("", 0, true).Single().Status == approval ||
                reader.First?.Rule.Id != target.Id) throw new Exception("Redacted approvals treated as missing");
            var timed = paused with { Data = state with { Until = now.AddMinutes(15), Rules = [target, other with { Enabled = true }] } };
            var preview = MainWindow.PreviewOf(timed);
            if (new Dashboard(timed).First?.Rule.Id != other.Id || preview.First?.Rule.Id != other.Id || preview.Held.Single().Id != target.Id)
                throw new Exception("Timed pause or resume preview offers a blocked display as first run");

            Page(0);
            await Show(paused);
            Dialogs.Answer = _ => { current = missing; return true; };
            Press(w, "NextAction");
            await Until(() => w.NextAction.Tag as string == "diagnostics", 3000, "Resume ignored lost data");
            if (sent.Count != 0 || !w.Connected || w.Pause.IsEnabled || w.Onboarding.IsVisible || w.Summary.IsVisible ||
                !w.Retry.IsVisible || !w.NextAction.IsEnabled || w.StateLineText != AutomationProperties.GetName(w.StateLine))
                throw new Exception("Unavailable data offered first run or resume");
            CheckLanguage(w, "storage unavailable");
            Press(w, "Retry");
            await Until(() => sent.Count == 1, 3000, "Retry did not request reconciliation");
            if (sent.Single().Op != Operation.Reconcile) throw new Exception("Unexpected mutation during recovery");
            Capture(w, "storage-unavailable");
            Press(w, "NextAction");
            if (!w.RestoreButton.IsVisible || !w.RestoreButton.IsEnabled || w.DiagBackup.IsEnabled)
                throw new Exception("Only the service-authorized restore should remain available");
            Page(1);
            if (w.CardEmpty.IsVisible || w.ListHelp.IsVisible || w.NewRule.IsEnabled || w.ListExport.IsEnabled)
                throw new Exception("Unavailable schedules appeared empty or editable");
            Page(3);
            if (w.DataActions.IsEnabled || w.Prefs.IsEnabled || w.SavePrefs.IsEnabled || w.Verify.IsEnabled)
                throw new Exception("Settings can overwrite unavailable data");

            Dialogs.Answer = text => { replies.Add(text); return false; };
            var original = Json.Write(new Configuration(1, new(), [other]));
            await File.WriteAllTextAsync(path, original);
            int picks = 0;
            w.PickExportFile = () => { picks++; current = missing; return path; };
            var export = w.DataActions.Children.OfType<Button>().Single(b => b.Content as string == T("JSON 내보내기"));
            void Export() => export.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, export));
            Export();
            if (picks != 0) throw new Exception("Disabled export reached the picker");
            await Show(paused);
            Export();
            await Until(() => replies.Count > 0, 3000, "Export did not report unreadable storage");
            if (picks != 1 || await File.ReadAllTextAsync(path) != original || export.IsEnabled)
                throw new Exception("Storage loss in the picker overwrote an existing file");
            await Show(empty);
            w.PickExportFile = () => path;
            Export();
            await Until(() => replies.Count == 2 && export.IsEnabled, 5000, "Valid empty export failed");
            if (Json.Read<Configuration>(await File.ReadAllTextAsync(path)).Rules.Length != 0)
                throw new Exception("Empty database was not exportable");
            Page(1);
            if (!w.CardEmpty.IsVisible || w.ClearFilters.IsVisible || w.CardEmpty.Text != T("등록된 예약이 없습니다."))
                throw new Exception("Empty database looks filtered");
            Page(0);
            CheckFirstRun(w);
            await Show(empty with { Data = empty.Data with { Until = now.AddHours(1) } });
            if (!w.KeepPaused.IsVisible || w.FirstPause.IsVisible || !w.StateLineText.Contains("09:00"))
                throw new Exception("Empty timed pause looks indefinite");
        }
        finally
        {
            Page(0);
            w.ReadService = read; w.SendService = send; w.PickExportFile = pick; Dialogs.Answer = answer;
            File.Delete(path);
            await w.SetSessionLocked(true);
            await w.SetSessionLocked(false);
        }
    }
}
