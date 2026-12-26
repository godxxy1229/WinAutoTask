using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using WinAutoTask.Core;
using WinAutoTask.Desktop;
using static WinAutoTask.Core.I18n;
using Trigger = WinAutoTask.Core.Trigger;

namespace WinAutoTask.UiChecks;

partial class Program
{
    static async Task CheckOverrideExpiry()
    {
        if (Application.Current is not App { OffscreenCheck: true }) throw new Exception("Offscreen checks only");
        var start = new DateTimeOffset(new DateTime(2027, 1, 1, 8, 59, 59, DateTimeKind.Local));
        var first = start.AddSeconds(1);
        var next = first.AddMinutes(1);
        var off = new Schedule { Name = "Lobby close", Start = DateOnly.FromDateTime(start.LocalDateTime),
            Enabled = true, Action = ActionKind.MonitorOff, Time = new(9, 0) };
        var on = off with { Id = Guid.NewGuid(), Name = "Lobby open", Action = ActionKind.MonitorOn, Time = new(9, 1) };
        var frame = new Snapshot(new State { Rules = [off, on], Version = 20, Paused = false }, start.AddHours(-1),
            start, true, true, true, [], [], "", 0, null);
        CheckHolidayCapacity(frame, off);
        var claimed = frame with { ClaimedSlots = [new(off.Id, [off.Start.DayNumber])] };
        var skip = new SkipPicker(claimed, off, true);
        if (skip.Plan?.Skipped.Single().Due != first.AddDays(1) || skip.Preview?.First.Single().Due != first.AddDays(1))
            throw new Exception("Skip dialog included an already claimed occurrence");

        var previousAnswer = Dialogs.Answer;
        var previousPresent = Dialogs.Present;
        List<Request> sent = [];
        var now = start;
        bool expireInTransit = false;
        async Task Exercise(Schedule[] rules, Func<MainWindow, Task> check)
        {
            sent.Clear();
            now = start;
            var state = frame.Data with { Rules = rules };
            var w = new MainWindow(true, 0)
            {
                EditClock = () => now, ReadHealth = () => default,
                ReadService = _ => Task.FromResult(new Response(View: frame with { Data = state, Now = now })),
                SendService = request =>
                {
                    sent.Add(request);
                    if (expireInTransit) now = first;
                    if (request.Until <= now) return Task.FromResult(new Response(T("예정 시각이 지났습니다. 일정을 다시 확인하세요.")));
                    state = state with { Rules = request.Rules!, Version = state.Version + 1 };
                    return Task.FromResult(new Response());
                }
            };
            try
            {
                Dialogs.Answer = _ => false;
                Dialogs.Present = _ => false;
                ShowEditCheck(w);
                await Until(() => w.Connected, 3000, "Missing mocked override snapshot");
                ((RadioButton)w.NavBar.Children[1]).IsChecked = true;
                w.TableMode.IsChecked = true;
                w.UpdateLayout();
                await check(w);
            }
            finally { Dialogs.Answer = previousAnswer; Dialogs.Present = previousPresent; w.Close(); }
        }

        foreach (bool inTransit in new[] { false, true })
        {
            expireInTransit = inTransit;
            await Exercise([on, off], async w =>
            {
                w.List.SelectAll();
                int prompts = 0;
                Dialogs.Present = dialog =>
                {
                    if (dialog.Input is not DayOffPicker picker) throw new Exception("Expected holiday review");
                    ShowEditCheck(dialog);
                    try
                    {
                        if (++prompts == 1)
                        {
                            Child<DatePicker>(picker)!.SelectedDate = start.LocalDateTime.Date;
                            if (picker.Plan is not { Applied: 2 } plan || plan.Deadline != first)
                                throw new Exception("Initial holiday decision did not cover the first run");
                            if (!inTransit) now = first.AddSeconds(1);
                            return true;
                        }
                        var consent = picker.Children.OfType<CheckBox>().Single();
                        if (prompts != 2 || !consent.IsVisible || consent.IsChecked != false || dialog.PrimaryButton.IsEnabled ||
                            picker.Plan is not { Applied: 0 } fresh || fresh.Rules[0] != on || fresh.Rules[1] != off)
                            throw new Exception("Elapsed display-off silently removed display-on");
                        CheckLanguage(dialog, "revised holiday");
                        if (inTransit) return false;
                        consent.IsChecked = true;
                        return dialog.PrimaryButton.IsEnabled;
                    }
                    finally { dialog.Close(); }
                };
                Press(w, "DayOffButton");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (prompts != 2 || sent is not [{ Op: Operation.Save } save])
                    throw new Exception("Holiday confirmation was lost or replayed");
                if (inTransit)
                {
                    if (save.Until != first || w.UndoButton.IsVisible) throw new Exception("Expired holiday reported success");
                    return;
                }
                if (save.Until != next || save.Rules![1] != off || save.Rules[0].Dates != "2027-01-01")
                    throw new Exception("Revised holiday saved the stale pair");
                Press(w, "UndoButton");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (sent.Count != 2 || sent[1].Until != next || sent[1].Rules![0] != on)
                    throw new Exception("Undo lost the first run it restores");
            });
        }

        expireInTransit = false;
        var held = on with { Trigger = Trigger.Once, SkipUntil = next };
        await Exercise([off, held], async w =>
        {
            w.CardsMode.IsChecked = true;
            w.UpdateLayout();
            var row = w.RuleCards.Items.OfType<RuleRow>().Single(r => r.Rule.Id == on.Id);
            var menu = w.BuildCardMenu(new Button { DataContext = row }, PlacementMode.Bottom)!;
            Dialogs.Answer = _ => { now = next.AddSeconds(1); return true; };
            menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, T("건너뛰기 취소")))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (now <= next || sent.Count != 0 || w.ChangeNote.Text != "") throw new Exception("Expired card clear reported success");
        });
        await Exercise([off, held], async w =>
        {
            // The clock on the client is still early. A pending snapshot reaches the actual deadline.
            var read = new TaskCompletionSource<Response>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool expired = false;
            w.ReadService = _ => read.Task;
            ((RadioButton)w.NavBar.Children[0]).IsChecked = true;
            ((RadioButton)w.NavBar.Children[1]).IsChecked = true;
            w.List.SelectedItem = w.List.Items.OfType<RuleRow>().Single(r => r.Rule.Id == on.Id);
            w.UpdateLayout();
            Dialogs.Present = dialog => dialog.Input is SkipPicker { Clearing: true };
            Dialogs.Answer = message => expired = message == T("예정 시각이 지났습니다. 일정을 다시 확인하세요.");
            Press(w, "SkipButton");
            read.SetResult(new(View: frame with { Data = frame.Data with { Rules = [off, held] }, Now = next }));
            await Until(() => expired || sent.Count != 0, 3000, "Missing clear expiry after a queued read");
            if (!expired || sent.Count != 0 || w.ChangeNote.Text != "") throw new Exception("A read advanced past the clear deadline");
        });
        await Exercise([off, held with { SkipUntil = next.AddDays(1) }], async w =>
        {
            w.List.SelectedItem = w.List.Items.OfType<RuleRow>().Single(r => r.Rule.Id == on.Id);
            Dialogs.Present = dialog => dialog.Input is SkipPicker { Clearing: true };
            Press(w, "SkipButton");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (sent is not [{ Op: Operation.Save } save] || save.Until != next || save.Rules![1].SkipUntil != null)
                throw new Exception("Clear deadline missed the first restored run inside a longer skip");
            now = next;
            Press(w, "UndoButton");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (sent.Count != 1 || w.UndoButton.IsVisible) throw new Exception("Undo reversed a clear after its deadline");
        });
        Console.WriteLine("PASS holiday and skip expiry" + suffix);
    }

    static void CheckHolidayCapacity(Snapshot view, Schedule sample)
    {
        var rules = Enumerable.Range(0, 256).Select(i => sample with { Id = Guid.NewGuid(), Name = "n" + i,
            Time = new TimeOnly(10, 0).AddMinutes(i), Revision = 9 }).ToArray();
        var picker = new DayOffPicker(view with { Data = view.Data with { Rules = rules } }, [.. rules.Select(r => r.Id)]);
        var dialog = picker.CreateDialog(null);
        var end = picker.Children.OfType<WrapPanel>().Single().Children.OfType<DatePicker>().Last();
        end.SelectedDate = view.Now.LocalDateTime.Date.AddDays(128);
        if (picker.Plan is not { Error: { } message, Applied: 0 } || dialog.PrimaryButton.IsEnabled ||
            AutomationProperties.GetHelpText(dialog.PrimaryButton) != message || !korean && Hangul(message))
            throw new Exception("An oversized holiday could close the picker");
        end.SelectedDate = view.Now.LocalDateTime.Date.AddDays(64);
        if (picker.Plan is not { Error: null, Applied: 256 } || !dialog.PrimaryButton.IsEnabled)
            throw new Exception("Shortening the holiday did not restore Apply");
    }
}
