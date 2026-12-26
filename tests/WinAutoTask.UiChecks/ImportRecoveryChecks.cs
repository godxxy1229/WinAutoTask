using System.Windows;
using System.Windows.Controls;
using WinAutoTask.Core;
using WinAutoTask.Desktop;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.UiChecks;

partial class Program
{
    // A display-only refresh can straddle a time change even if the profile version stays put.
    static async Task CheckResumeBoundary(Snapshot view, Schedule open, Schedule close)
    {
        var off = close with { Time = new(9, 1) };
        var power = close with { Id = Guid.NewGuid(), Name = "Office", Time = new(9, 10), Action = ActionKind.Shutdown };
        var current = view with { Data = view.Data with { Paused = true, Rules = [open, off, power] } };
        var before = MainWindow.PreviewOf(current);
        if (before.Power.Length > 0 || before.First?.Rule.Id != open.Id || before.ValidUntil != current.Now.AddSeconds(1))
            throw new Exception("First resume review was incorrect");
        var refresh = new TaskCompletionSource<Response>(TaskCreationOptions.RunContinuationsAsynchronously);
        var display = new TaskCompletionSource<Response>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new List<Request>();
        var prompts = new List<string>();
        var answer = Dialogs.Answer;
        var w = new MainWindow(true, 0)
        {
            ReadService = _ => Task.FromResult(new Response(View: current)),
            SendService = r => { sent.Add(r); return Task.FromResult(new Response()); }
        };
        try
        {
            ShowEditCheck(w);
            await Until(() => w.Connected, 3000, "Resume test window did not connect");
            int reads = 0;
            w.ReadService = _ => (++reads) switch
            {
                2 => refresh.Task,
                3 => display.Task,
                _ => Task.FromResult(new Response(View: current))
            };
            Dialogs.Answer = message => { prompts.Add(message); return true; };
            Press(w, w.NextAction.IsVisible && w.NextAction.Tag as string == "resume" ? "NextAction" : "Pause");
            await Until(() => reads == 2, 3000, "Post-confirmation check missing");
            ((RadioButton)w.NavBar.Children[2]).IsChecked = true;
            refresh.SetResult(new(View: current));
            await Until(() => reads == 3, 3000, "Overlapping display read missing");
            if (sent.Count != 0) throw new Exception("A queued read was bypassed");
            current = current with { Now = current.Now.AddSeconds(2) };
            display.SetResult(new(View: current));
            await Until(() => sent.Count > 0, 3000, "Reconfirmed resume was not delivered");
            if (prompts.Count != 2 || !prompts[1].Contains(T("10분 안의 전원 작업 {0}건", 1)) ||
                sent is not [{ Op: Operation.Resume } resume] || resume.Until != current.Now.AddSeconds(59))
                throw new Exception("Resume bypassed a changed first run or power warning");
        }
        finally
        {
            refresh.TrySetResult(new(View: current));
            display.TrySetResult(new(View: current));
            Dialogs.Answer = answer;
            w.Close();
        }
    }

    static async Task CheckSlowSaveStop(Snapshot view, Schedule close)
    {
        foreach (bool delayReadBack in new[] { false, true })
        {
            var slow = new TaskCompletionSource<Response>(TaskCreationOptions.RunContinuationsAsynchronously);
            var model = view;
            bool holdRead = false;
            var requests = new List<Request>();
            var prior = Dialogs.Answer;
            var w = new MainWindow(true, 0)
            {
                ReadService = _ =>
                {
                    if (!holdRead) return Task.FromResult(new Response(View: model));
                    holdRead = false;
                    return slow.Task;
                },
                SendService = r =>
                {
                    requests.Add(r);
                    model = model with { Data = model.Data with { Version = model.Data.Version + 1,
                        Rules = r.Rules ?? model.Data.Rules, Paused = r.Op == Operation.Pause || model.Data.Paused } };
                    if (r.Op == Operation.Save)
                    {
                        if (!delayReadBack) return slow.Task;
                        holdRead = true;
                    }
                    return Task.FromResult(new Response());
                }
            };
            try
            {
                ShowEditCheck(w);
                await Until(() => w.Connected, 3000, "Save test window did not connect");
                ((RadioButton)w.NavBar.Children[1]).IsChecked = true;
                w.TableMode.IsChecked = true;
                w.UpdateLayout();
                Press(SwitchFor(w, close.Id));
                await Until(() => requests.Count == 1 && !holdRead, 3000, "Save did not start");
                if (w.NewRule.IsEnabled || !w.Pause.IsEnabled) throw new Exception("Save must allow only Stop");
                Dialogs.Answer = _ => false;
                Press(w, "Pause");
                if (requests.Count != 1) throw new Exception("Cancelled pause was sent");
                Dialogs.Answer = _ => true;
                Press(w, "Pause");
                if (delayReadBack) slow.SetResult(new(View: model));
                await Until(() => requests.Count == 2, 3000, "A slow save blocked a confirmed stop");
                if (requests is not [{ Op: Operation.Save }, { Op: Operation.Pause, Until: null } stop] ||
                    stop.Version != view.Data.Version + 1)
                    throw new Exception("Stop did not check the current state while saving");
                if (!delayReadBack) slow.SetResult(new());
                await Until(() => w.List.Tag is true, 3000, "Edit lock did not clear after stopping");
                if (!model.Data.Paused || model.Data.Rules.Single(r => r.Id == close.Id).Enabled)
                    throw new Exception("Stop lost the saved edit or resumed automation");
            }
            finally
            {
                slow.TrySetResult(new(View: model));
                Dialogs.Answer = prior;
                w.Close();
            }
        }
    }

    static async Task CheckImportRepair()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var friday = today.AddDays(1 + (7 + (int)DayOfWeek.Friday - (int)today.AddDays(1).DayOfWeek) % 7);
        var later = new Schedule { Name = korean ? "안내 화면" : "Lobby", Enabled = true, Time = new(9, 1),
            Days = Planner.Bit(DayOfWeek.Friday), Start = friday.AddDays(7), Action = ActionKind.MonitorOn };
        var state = new State { Version = 27, Rules = [later], Paused = false };
        const string source = "09:00:00:000//Monitor//Off//Friday\n09:01:00:000//Monitor//On//Friday";
        var plan = Migration.Parse(source, state.Settings, friday);
        var review = Offscreen(new ImportReview(state, plan, false, "Lobby.txt", true));
        try
        {
            review.Show();
            await Task.Delay(300);
            var choices = (StackPanel)review.FindName("StartOptions");
            var box = choices.Children.OfType<CheckBox>().Single();
            if (review.Current is not { Added: [{ Enabled: false, RequiresReview: true }] } before ||
                !before.Rows[0].HeldOff || box.IsChecked != false || before.Request?.Until != null ||
                !System.Windows.Automation.AutomationProperties.GetName(box).Contains(later.Name))
                throw new Exception("Import did not hold the affected OFF while waiting for consent");
            CheckLanguage(review, "automatic on import review");
            Capture(review, "import-repair");
            var table = (DataGrid)review.FindName("Table");
            table.SelectedIndex = 0;
            review.UpdateLayout();
            var detail = (TextBox)review.FindName("SelectedDetail");
            if (!detail.IsVisible || !detail.IsReadOnly || detail.TextWrapping != TextWrapping.Wrap ||
                !detail.Text.Contains(review.Rows[0].Reason) || !detail.Text.Contains("09:01"))
                throw new Exception("Selected import reminder lost its automatic ON details");
            Press(box);
            review.UpdateLayout();
            if (review.Current is not { Added: [{ Enabled: true }] } accepted ||
                accepted.Request is not { Op: Operation.Save, Until: not null } change ||
                change.Rules!.Single(r => r.Id == later.Id).Start != friday ||
                change.Until != Planner.Resolve(friday, new(9, 0), TimeZoneInfo.Local))
                throw new Exception("Explicitly accepting the earlier ON did not repair the first pair");
            Press(box);
            if (review.Current!.Added.Single().Enabled || state.Rules[0] != later)
                throw new Exception("Withdrawing consent changed the original schedule");
        }
        finally { review.Close(); }
    }
}
