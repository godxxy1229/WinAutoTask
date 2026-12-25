using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using WinAutoTask.Core;
using WinAutoTask.Desktop;
using WinAutoTask.Windows;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.UiChecks;

partial class Program
{
    static string PausedText => T("모두 중지했습니다. 직접 재개할 때까지 예약을 실행하지 않습니다.");

    /// <summary>What is said about a pause request for each answer and each state read afterwards, and when an edit still fits.</summary>
    static void CheckPauseReports()
    {
        var now = DateTimeOffset.Now;
        var rule = new Schedule { Name = "x", Enabled = true };
        var running = new State { Version = 5, Paused = false, Rules = [rule] };
        var paused = running with { Version = 6, Paused = true };
        var timed = paused with { Until = now.AddHours(1) };
        Snapshot View(State data, params string[] issues) => new(data, now.AddHours(-1), now, false, true, true, [.. issues.Select(i => T(i))], [], "", 0, null);
        void Expect(PauseReply reply, Snapshot? view, PauseStep step, string part, DateTimeOffset? until = null)
        {
            var report = PauseReport.Of(reply, view, until);
            if (report.Step != step || !report.Text.Contains(part)) throw new Exception($"Pause report {reply.Delivery}: {report.Step} {report.Text}");
            if (!korean && Hangul(report.Text)) throw new Exception("Untranslated pause report: " + report.Text);
        }
        PauseReply accepted = new(PauseDelivery.Accepted), refused = new(PauseDelivery.Refused, "reason"),
            lost = new(PauseDelivery.Unknown), unsent = new(PauseDelivery.NotSent);
        // Accepted and fully checked are two steps. A failed backup does not keep the check open.
        Expect(accepted, View(paused, "Windows 예약 대조 중"), PauseStep.Checking, T("Windows 예약 대조 중"));
        Expect(accepted, View(paused, "트레이 중지 응답 대기 중", "진행 중인 작업 취소 확인 필요"), PauseStep.Checking, T("진행 중인 작업 취소 확인 필요"));
        Expect(accepted, View(paused, "백업 실패 · 저장소 확인"), PauseStep.Done, T("이미 전달된 요청은 취소하지 못할 수 있습니다."));
        // The state decides. The service can hold automation and still answer with an error, and an answer can get lost.
        Expect(refused, View(paused, "저장소 응답 대기"), PauseStep.Checking, T("저장소 응답 대기"));
        Expect(lost, View(paused), PauseStep.Done, PausedText);
        foreach (var reply in new[] { refused, lost, unsent }) Expect(reply, View(running), PauseStep.NotDone, T("아직 중지되지 않았습니다."));
        Expect(refused, View(running), PauseStep.NotDone, "reason");
        Expect(accepted, View(running), PauseStep.NotDone, T("중지 요청은 접수됐지만 지금은 자동화가 실행 중입니다. 다른 곳에서 재개했을 수 있습니다."));
        // Without a read nothing claims a result. A timed pause is not the requested pause without an end.
        foreach (var reply in new[] { accepted, refused, lost, unsent }) Expect(reply, null, PauseStep.Unknown, "");
        Expect(accepted, View(timed), PauseStep.NotDone, Ui.Local(timed.Until!.Value, "MM.dd HH:mm"));
        Expect(accepted, View(timed), PauseStep.Done, "", timed.Until);

        // An edit fits while only a stricter pause was added. It never fits when automation would run sooner than shown.
        if (!EditDrafts.SameBasis(running, paused) || !EditDrafts.SameBasis(running, timed) || !EditDrafts.SameBasis(timed, paused with { Version = 7 }) ||
            EditDrafts.SameBasis(paused, running with { Version = 7 }) || EditDrafts.SameBasis(paused, timed with { Version = 7 }) ||
            EditDrafts.SameBasis(running, paused with { Rules = [rule with { Value = "y" }] }) ||
            EditDrafts.SameBasis(running, paused with { VerifiedDisplays = ["z"] }) ||
            EditDrafts.SameBasis(running, paused with { Settings = new(StartWait: 9) })) throw new Exception("Wrong decision about an edit after a change");
        var elsewhere = running with { Version = 8, Rules = [rule with { Revision = 4, SkipUntil = now.AddDays(2), Value = "other" }] };
        var sooner = timed with { Until = now.AddMinutes(5) };
        if (EditDrafts.SameBasis(timed, sooner) || EditDrafts.SameBasis(timed, sooner with { Version = 9 }) ||
            !EditDrafts.SameBasis(sooner, timed) || EditDrafts.SameBasis(View(sooner), View(sooner) with { Now = now.AddMinutes(5) }))
            throw new Exception("A shorter or elapsed pause did not invalidate the preview");
        Expect(accepted, View(sooner), PauseStep.NotDone, Ui.Local(sooner.Until!.Value, "MM.dd HH:mm"), timed.Until);
        Expect(accepted, View(sooner), PauseStep.Done, Ui.Local(sooner.Until!.Value, "MM.dd HH:mm"), sooner.Until);
        CheckEditConflicts(View(running));
        if (!EditDrafts.Stored(rule, elsewhere with { Rules = [rule with { Revision = 9 }] }) || EditDrafts.Stored(rule, elsewhere)) throw new Exception("Wrong stored check");

        // A changed timed pause keeps the chosen length, but never starts on one that newly brings the resume forward.
        DateTimeOffset nine = new(DateTime.SpecifyKind(DateTime.Today.AddHours(9), DateTimeKind.Local));
        PausePicker Change(DateTimeOffset end) => new(View(paused with { Until = end }) with { Now = nine }, () => nine);
        var picker = Change(nine.AddHours(3));
        picker.Select(T("오늘까지"));
        if (picker.SelectedLabel != T("오늘까지")) throw new Exception("The chosen pause length was lost");
        picker = Change(nine.AddHours(3));
        picker.Select(T("지금부터 1시간"));
        if (picker.SelectedLabel != T("1시간 연장") || picker.Confirmed() != nine.AddHours(4)) throw new Exception("A longer pause was shortened by an earlier choice");
        picker.Select(T("지금부터 1시간"), shorten: true);
        if (picker.Confirmed() != nine.AddHours(1)) throw new Exception("A deliberate shorter pause was lost");
        Console.WriteLine("PASS pause reports for every answer and state, and edits after a pause or a conflict");
    }

    /// <summary>Runs the dispatcher from inside a dialog hook, as an open modal dialog does.</summary>
    static void PumpUntil(Func<bool> done, string failure)
    {
        var frame = new DispatcherFrame();
        var limit = System.Diagnostics.Stopwatch.StartNew();
        var check = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        check.Tick += (_, _) => { if (done() || limit.ElapsedMilliseconds > 9000) frame.Continue = false; };
        check.Start();
        Dispatcher.PushFrame(frame);
        check.Stop();
        if (!done()) throw new TimeoutException(failure);
    }
    /// <summary>A change by someone else while a dialog of this window is open.</summary>
    static void Outside(Func<State, Request> change)
    {
        var work = Task.Run(async () =>
        {
            var s = (await Transport.Call(new(Operation.Read), true)).View!.Data;
            return await Transport.Call(change(s) with { Version = s.Version }, true);
        });
        PumpUntil(() => work.IsCompleted, "The outside change did not finish");
        if (work.Result.Error is { } error) throw new Exception(error);
    }
    static string MessageOf(FluentDialog dialog) =>
        Child<TextBox>(dialog)?.Text ?? System.Windows.Automation.AutomationProperties.GetHelpText(dialog);

    /// <summary>
    /// The pause offered inside an open editor: one request, honest steps, input kept, and saving afterwards. A lost answer
    /// never reads as paused. An edit that no longer fits opens again with the same input. Starts and ends with automation running.
    /// </summary>
    static async Task CheckPauseNow(MainWindow w, Func<Request, Task<Response>> send, List<string> asked, Func<State, Editor> edit)
    {
        async Task<Snapshot> Read() => (await send(new(Operation.Read))).View!;
        async Task Run()
        {
            var s = (await Read()).Data;
            if (s.Paused) await send(new(Operation.Resume) { Version = s.Version });
            await Until(() => w.Connected && w.Pause.Content as string == T("모두 일시 중지"), 8000, "Automation did not return to the running state");
        }
        static void Click(Editor editor)
        {
            var button = WaitingStrip.Find(editor)?.Offer ?? throw new Exception("The editor does not offer the pause");
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
        }
        static bool Says(Editor editor, string text) => WaitingStrip.Find(editor)?.Text.StartsWith(text, StringComparison.Ordinal) == true;
        var before = Dialogs.Present;
        var rules = (await Read()).Data.Rules;
        Editor? open = null;
        try
        {
            // The practice has made-up pause buttons. A real request closes it first and then asks on its own.
            asked.Clear();
            var practice = new PracticeView().CreateDialog(w);
            practice.WindowStartupLocation = WindowStartupLocation.Manual;
            practice.Left = practice.Top = -20000; practice.ShowActivated = practice.ShowInTaskbar = false;
            practice.Show();
            w.NavigateTo(4);
            if (practice.IsVisible || WaitingStrip.Find(practice) != null || asked.Count != 0) throw new Exception("A real pause request appeared in the practice");
            await Until(() => asked.Count > 0, 6000, "The pause request was lost with the practice");
            await Task.Delay(500);
            if (asked is not [var only] || only != T("모두 일시 중지") || (await Read()).Data.Paused) throw new Exception("Expected one confirmation after the practice: " + string.Join(" | ", asked));

            // One request, no second question. Nothing claims a pause before the service has answered.
            asked.Clear();
            open = edit((await Read()).Data);
            string input = open.RuleName.Text;
            w.NavigateTo(4);
            var gate = new TaskCompletionSource();
            int sent = 0;
            w.SendService = async request => { sent++; await gate.Task; return await send(request); };
            Click(open);
            w.NavigateTo(4);
            if (WaitingStrip.Find(open) is not { Offer: null } strip || strip.Text != PauseReport.Sending.Text || w.StateLineText != strip.Text || (await Read()).Data.Paused)
                throw new Exception("A pause that is still being sent is not shown as pending");
            gate.SetResult();
            await Until(() => w.Waiting == null && Says(open, PausedText), 8000, "The pause was not reported: " + WaitingStrip.Find(open)?.Text);
            if ((await Read()).Data is not { Paused: true, Until: null } || sent != 1 || asked.Count != 0 || !open.IsVisible || open.RuleName.Text != input)
                throw new Exception($"Expected one pause without an end and the same input: sent {sent}, " + string.Join(" | ", asked));
            CheckLanguage(open, "pause from the editor");
            Capture(open, "pause-now");

            // Resumed elsewhere, then a pause without an answer and without a connection.
            await Run();
            await Until(() => WaitingStrip.Find(open)?.Offer != null, 8000, "A resumed state is still shown as paused");
            w.SendService = _ => Task.FromException<Response>(new TimeoutException());
            w.ReadService = _ => Task.FromException<Response>(new TimeoutException());
            Click(open);
            await Until(() => Says(open, T("중지 여부를 확인할 수 없습니다. 연결되면 다시 확인합니다.")), 8000, "A lost answer was not reported");
            w.SendService = null; w.ReadService = null;
            await Until(() => Says(open, T("아직 중지되지 않았습니다.")) && WaitingStrip.Find(open)?.Offer != null, 8000, "The running state was not reported after reconnecting");
            if (w.Waiting != TrayIntent.Pause || asked.Count != 0) throw new Exception("A failed pause does not keep waiting");
            open.Close();
            await Until(() => asked.Count > 0, 6000, "A failed pause was dropped with the editor");
            await Task.Delay(700);
            if (asked is not [var title] || title != T("모두 일시 중지") || (await Read()).Data.Paused) throw new Exception("Expected one confirmation: " + string.Join(" | ", asked));

            // The real edit path. Exceptions from the hook are kept, because the window calls it from an event handler.
            Exception? problem = null;
            int opened = 0, questions = 0;
            string closing = "";
            void Host(Action<Editor> body) => w.ShowEditor = editor =>
            {
                opened++;
                try
                {
                    if (opened > 2) throw new Exception("The editor keeps opening");
                    editor.WindowStartupLocation = WindowStartupLocation.Manual;
                    editor.Left = editor.Top = -20000; editor.ShowActivated = editor.ShowInTaskbar = false;
                    editor.Show();
                    body(editor);
                    // Saving ends with DialogResult, which only a modal window accepts. The draft is stored before that.
                    try { editor.Commit(editor, new RoutedEventArgs()); } catch (InvalidOperationException) { }
                    if (editor.Saved == null) throw new Exception("The editor refused the draft: " + editor.Error.Text);
                    return true;
                }
                catch (Exception e) { problem = e; return false; }
                finally { if (editor.IsVisible) editor.Close(); }
            };
            async Task Stored(string name)
            {
                for (int i = 0; i < 80 && problem == null; i++)
                {
                    if ((await Read()).Data.Rules.Any(r => r.Name == name)) { await Task.Delay(300); return; }
                    await Task.Delay(100);
                }
                throw new Exception("Not saved: " + name, problem);
            }
            void Fill(Editor editor, string name) { editor.EnabledBox.IsChecked = false; editor.RuleName.Text = name; }

            // Pausing raises the version. The edit is still saved, without another question.
            asked.Clear();
            await Until(() => w.Pause.IsEnabled, 5000, "The window is busy");
            Host(editor =>
            {
                Fill(editor, "Saved after a pause");
                w.NavigateTo(4);
                Click(editor);
                PumpUntil(() => Says(editor, PausedText), "No pause before saving");
                // The window is closed during the read before the save, when no dialog is open any more.
                w.ReadService = request =>
                {
                    if (w.OwnedWindows.OfType<Editor>().Any(x => x.IsVisible)) return send(request);
                    w.ReadService = null;
                    w.Close();
                    closing = w.EventNoteText.Text;
                    return send(request);
                };
            });
            w.NavigateTo(2);
            await Stored("Saved after a pause");
            if (opened != 1 || asked.Count != 0 || !(await Read()).Data.Paused) throw new Exception("A pause got in the way of saving: " + string.Join(" | ", asked));
            if (!w.IsVisible || closing != T("예약을 저장하고 있습니다. 끝난 뒤 창을 닫으세요.")) throw new Exception("The window closed before the edit was saved: " + closing);

            // Someone else saves meanwhile. The same input opens again, asks before it is dropped and is saved on the new state.
            await Run();
            opened = 0;
            Dialogs.Present = dialog =>
            {
                if (dialog.Title == T("편집 취소")) { questions++; return false; }
                asked.Add(MessageOf(dialog));
                return true;
            };
            Host(editor =>
            {
                if (opened == 1)
                {
                    Fill(editor, "Draft kept");
                    Outside(s => new(Operation.Save) { Rules = [.. s.Rules, new() { Name = "Outside", Action = ActionKind.Notice, Value = "x" }] });
                    return;
                }
                if (editor.RuleName.Text != "Draft kept") throw new Exception("The draft was lost after a conflict");
                // One question, also while the time is not valid.
                int? minute = editor.Minute.Number;
                editor.Minute.Digits.Text = "";
                editor.Close();
                if (!editor.IsVisible || questions != 1) throw new Exception("The reopened draft closes without a question");
                editor.Minute.Set(minute ?? 0);
            });
            w.NavigateTo(2);
            await Stored("Draft kept");
            if (opened != 2 || asked.Count != 1 || (await Read()).Data.Rules.All(r => r.Name != "Outside"))
                throw new Exception("Expected one conflict and both schedules: " + string.Join(" | ", asked));

            // A second writer also changes the time during the comparison. The first approval must send nothing.
            await Until(() => w.Pause.IsEnabled, 5000, "Still saving a new schedule");
            w.TableMode.IsChecked = true;
            var row = w.List.Items.OfType<RuleRow>().First(r => r.Rule.Enabled && r.Rule.Action == ActionKind.Notice);
            var id = row.Rule.Id;
            w.List.SelectedItems.Clear();
            w.List.SelectedItem = row;
            w.UpdateLayout();
            int comparisons = 0, saves = 0;
            opened = 0;
            void Reschedule(int hour) => Outside(s => new(Operation.Save) { Rules = s.Rules.Select(r =>
                r.Id == id ? r with { Time = new(hour, 0), Enabled = false } : r).ToArray() });
            Host(editor =>
            {
                if (opened == 1) { editor.RuleName.Text = "Shared rename"; Reschedule(22); }
                else if (!editor.Unsaved || editor.RuleName.Text != "Shared rename") throw new Exception("Lost the reviewed draft");
            });
            Dialogs.Present = dialog =>
            {
                if (dialog.Input is EditReview && ++comparisons == 1) Reschedule(23);
                return true;
            };
            w.SendService = request => { if (request.Op == Operation.Save) saves++; return send(request); };
            Press(w, "EditButton");
            await Stored("Shared rename");
            if (opened != 2 || comparisons != 2 || saves != 1 ||
                (await Read()).Data.Rules.Single(r => r.Id == id) is not { Enabled: false, Time.Hour: 23 })
                throw new Exception("A stale review was applied or an outside edit was lost");
            Console.WriteLine("PASS pause from an open editor: one request, pending, done and unknown, retry kept, edits saved or reopened");
        }
        finally
        {
            w.SendService = null; w.ReadService = null; w.ShowEditor = null;
            Dialogs.Present = before;
            if (open is { IsVisible: true }) open.Close();
            await send(new(Operation.Save) { Version = (await Read()).Data.Version, Rules = rules });
            await Run();
            asked.Clear();
        }
    }
}
