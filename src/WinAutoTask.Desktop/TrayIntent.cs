using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using WinAutoTask.Core;
using WinAutoTask.Windows;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

/// <summary>What the tray asked for. Pause never turns into resume, whatever the state is when it is handled.</summary>
internal enum TrayIntent { Pause, Resume }

/// <summary>
/// Pause and resume requests from the tray. A request that arrives while a dialog is open or a change is being saved is
/// kept and announced at once. When the window is free, the service is read again and the confirmation opens one time.
/// Repeated clicks keep one request, the latest one. A waiting pause can also be sent at once from the open dialog. That
/// pause has no end, so it never authorizes a later resume. Everything else needs the confirmation.
/// </summary>
public partial class MainWindow
{
    TrayIntent? waiting;
    bool pausing, following, deferred, stopping, editing;
    int freeTicks;
    // Counts successful reads, so a request is only settled by a state that was read after it arrived.
    long reads, askedAt;
    // Runs only while a request is waiting.
    readonly DispatcherTimer intentTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
    long noteUntil;
    // The pause sent from an open dialog: how it ended, what the state read since then says, and when a finished one goes away.
    PauseReply? pauseReply;
    PauseReport? pauseReport;
    long reportUntil;
    Task stopTask = Task.CompletedTask;
    // Versions around a pause sent from here when it was the only change. See Change.
    (long From, long To)? pauseStep;

    internal TrayIntent? Waiting => waiting;
    static TrayIntent? IntentOf(int command) => command switch { 4 => TrayIntent.Pause, 6 => TrayIntent.Resume, _ => null };
    string WaitingText(TrayIntent wanted)
    {
        if (wanted == TrayIntent.Resume) return T("아직 재개하지 않았습니다. 열린 창을 닫거나 저장이 끝나면 재개 확인을 표시합니다.");
        if (pauseReport != null) return pauseReport.Text;
        if (!connected) return T("중지 여부를 확인할 수 없습니다. 열린 창을 닫거나 저장이 끝나면 중지 확인을 표시합니다.");
        if (vm?.TimedPauseNotice is { Length: > 0 } notice) return notice + " · " + T("자동 재개 취소 대기 중");
        return T("아직 중지되지 않았습니다. 열린 창을 닫거나 저장이 끝나면 중지 확인을 표시합니다.");
    }
    // A timer can still restart automation, even if a pause is in effect right now.
    static bool Settled(TrayIntent wanted, State data) => wanted == TrayIntent.Pause
        ? data is { Paused: true, Until: null } : !data.Paused;
    /// <summary>First line of a message about a pause that was not sent. Without a connection the state is unknown.</summary>
    string NotYet => !connected || model == null ? T("중지 여부를 확인할 수 없습니다.") + "\n" :
        model.Data.Paused ? "" : T("아직 중지되지 않았습니다.") + "\n";
    // IsThreadModal also covers the Windows file pickers, which are not in OwnedWindows.
    bool DialogOpen => !IsEnabled || ComponentDispatcher.IsThreadModal || TopDialog() != null;
    bool IntentBlocked => DialogOpen || working || pausing || previewingResume || stopping || editing;

    /// <summary>The innermost visible window owned by this one. A dialog opened from the editor comes before the editor.</summary>
    Window? TopDialog()
    {
        Window? top = null;
        for (Window at = this; at.OwnedWindows.OfType<Window>().LastOrDefault(w => w.IsVisible) is { } next; at = next) top = next;
        return top;
    }
    void BringForward()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (TopDialog() is { } top) top.Activate();
        else Activate();
    }
    static bool IsPractice(Window? window) => window is FluentDialog { Input: PracticeView };
    /// <summary>
    /// Closes the optional practice. It has made-up pause and resume buttons, so a real request never appears next to them.
    /// Nothing in it is stored.
    /// </summary>
    bool DismissPractice()
    {
        if (TopDialog() is not { } top || !IsPractice(top)) return false;
        top.Close();
        return true;
    }

    void Follow(TrayIntent wanted)
    {
        HideNote();
        bool dismissed = DismissPractice();
        if (stopping && wanted == TrayIntent.Pause)
        {
            waiting = wanted;
            BringForward();
            return;
        }
        if (!stopping) pauseReport = null;
        if (wanted == TrayIntent.Pause ? pausing : previewingResume)
        {
            // This confirmation is already open or being sent. Another click only brings it forward.
            waiting = null;
            ShowWaiting();
            BringForward();
            return;
        }
        waiting = wanted;
        askedAt = reads;
        if (!ready) return; // LoadedUi continues with it.
        // The practice is still unwinding after its close, so the request continues from the timer.
        if (!dismissed && !IntentBlocked) { ContinueIntent(); return; }
        deferred = true;
        freeTicks = 0;
        ShowWaiting();
        BringForward();
        intentTimer.Start();
    }

    void IntentTick()
    {
        UpdateReport();
        if (waiting != null) DismissPractice();
        if (!CanRefresh || waiting == null && pauseReport == null) { ShowWaiting(); intentTimer.Stop(); return; }
        if (stopping || waiting is not { } wanted) { ShowWaiting(); return; }
        if (connected && model != null && reads > askedAt && Settled(wanted, model.Data))
        {
            // Another operator, a schedule or this window already did it.
            waiting = null;
            if (pauseReport == null) intentTimer.Stop();
            ShowWaiting();
            ShowAlready(wanted);
            return;
        }
        if (IntentBlocked || following) { freeTicks = 0; ShowWaiting(); return; }
        // Two free ticks let a step between two dialogs or a save after a closed editor start first.
        if (++freeTicks < 2) return;
        freeTicks = 0;
        ContinueIntent();
    }

    async void ContinueIntent()
    {
        if (following || waiting == null || !CanRefresh) return;
        following = true;
        try
        {
            BringForward();
            // A deferred request keeps the page the user was working on.
            if (!deferred) SelectPage(0);
            // The tray may have shown an older state, so the decision uses a state read now.
            await Refresh(true);
            if (!CanRefresh || IntentBlocked || waiting is not { } wanted) return;
            waiting = null;
            deferred = false;
            ShowWaiting();
            await Apply(wanted);
        }
        finally
        {
            following = false;
            if (waiting != null && CanRefresh) { deferred = true; intentTimer.Start(); }
            else if (pauseReport == null) intentTimer.Stop();
        }
    }

    async Task Apply(TrayIntent wanted)
    {
        bool pause = wanted == TrayIntent.Pause;
        string notYet = pause ? NotYet : "";
        if (!connected || model is not { } view) Info(notYet + T("서비스에 연결된 후 다시 시도하세요."));
        else if (Settled(wanted, view.Data)) ShowAlready(wanted);
        else if (!CanEdit) Info((pause && view.Data.Paused ? vm!.TimedPauseNotice + "\n" : notYet) + T("현재 작업 상태와 운영자 권한을 확인하세요."));
        else if (pause && view.Data.Paused) await ConfirmStayPaused(vm!.TimedPauseNotice);
        else if (pause) await PauseWithPicker();
        else await ResumeWithPreview();
    }

    void ShowAlready(TrayIntent wanted) => ShowNote(wanted == TrayIntent.Pause
        ? T("중지 중 · 직접 재개할 때까지") : T("자동화가 일시 중지되어 있지 않습니다."));

    void ShowWaiting()
    {
        UpdateStateLine();
        string? text = pauseReport?.Text ?? (waiting is { } wanted ? WaitingText(wanted) : null);
        // The service checks the permission again. A user known to be read-only gets no action that can only fail.
        bool offer = !stopping && (pauseReport?.CanRetry ?? waiting == TrayIntent.Pause) && model?.CanEdit != false;
        string action = connected && model?.Data is { Paused: true, Until: not null } ? T("자동 재개 취소") : T("지금 모두 중지");
        var top = TopDialog();
        for (Window? at = this; at != null; at = at.OwnedWindows.OfType<Window>().LastOrDefault(w => w.IsVisible))
            if (at == this) continue;
            else if (at != top || IsPractice(at)) WaitingStrip.Set(at, null);
            else WaitingStrip.Set(at, text, offer ? action : null,
                T("직접 재개할 때까지 모두 중지합니다. 열린 창의 입력은 그대로 둡니다."), PauseNow, pauseReport?.InPlace == true);
    }

    /// <summary>
    /// Sends the waiting pause while a dialog stays open. The label names exactly what happens, so there is no second
    /// question. It does not wait for a save in progress, because the service always accepts a pause without an end.
    /// </summary>
    void PauseNow()
    {
        if (stopping || !CanRefresh) return;
        stopTask = StopNow();
    }
    async Task StopNow()
    {
        stopping = true;
        // Also after an earlier pause was settled. A retry that fails must keep waiting for its confirmation.
        waiting = TrayIntent.Pause;
        askedAt = reads;
        pauseReport = PauseReport.Sending;
        reportUntil = 0;
        ShowWaiting();
        intentTimer.Start();
        try
        {
            if (!connected || model?.CanEdit != true) await Refresh(true);
            pauseReply = !connected || model == null ? new(PauseDelivery.NotSent) :
                !model.CanEdit ? new(PauseDelivery.Refused, T("현재 작업 상태와 운영자 권한을 확인하세요.")) :
                await Deliver(model.Data.Version, null);
        }
        finally { stopping = false; }
        if (!CanRefresh) return;
        UpdateReport();
        ShowWaiting();
    }
    /// <summary>
    /// Follows the state after a pause sent from a dialog. A request that did not work keeps waiting, so its confirmation
    /// still opens after the dialog. Without a dialog the state line and the banner already show the same facts.
    /// </summary>
    void UpdateReport()
    {
        if (stopping || pauseReport == null || pauseReply is not { } reply) return;
        var next = PauseReport.Of(reply, connected ? model : null);
        if (next.InPlace && waiting == TrayIntent.Pause) waiting = null;
        if (next.Step != PauseStep.Done) reportUntil = 0;
        else if (reportUntil == 0) reportUntil = Environment.TickCount64 + 12000;
        // A resume asked for since then has its own line.
        pauseReport = !DialogOpen || waiting == TrayIntent.Resume || reportUntil != 0 && Environment.TickCount64 > reportUntil ? null : next;
    }
    /// <summary>Sends one pause and reads the state back, whatever the answer was.</summary>
    async Task<PauseReply> Deliver(long version, DateTimeOffset? until)
    {
        var before = model?.Data;
        PauseReply reply;
        try
        {
            var answer = await Send(new(Operation.Pause) { Version = version, Until = until });
            reply = answer.Error is { } error ? new(PauseDelivery.Refused, error) : new(PauseDelivery.Accepted);
        }
        catch (Exception e) { reply = new(CallFault.Undelivered(e) ? PauseDelivery.NotSent : PauseDelivery.Unknown); }
        await Refresh(true);
        if (before != null && connected && model is { } after && before.Version != after.Data.Version && EditDrafts.SameBasis(before, after.Data))
            pauseStep = (pauseStep is { } step && step.To == before.Version ? step.From : before.Version, after.Data.Version);
        return reply;
    }

    void ShowNote(string text)
    {
        noteUntil = Environment.TickCount64 + 12000;
        EventNoteText.Text = text;
        EventNote.Visibility = Visibility.Visible;
        Announce(EventNoteText);
    }
    void HideNote() => EventNote.Visibility = Visibility.Collapsed;
    void ExpireNote() { if (EventNote.IsVisible && Environment.TickCount64 > noteUntil) HideNote(); }

    async Task PauseWithPicker()
    {
        if (pausing || !CanEdit || model is not { Data.Paused: false } view) return;
        pausing = true;
        try { await ChoosePause(view); }
        finally { pausing = false; }
    }

    /// <summary>
    /// Starts a pause or changes the end of a timed one. A pause without an end is sent whatever changed meanwhile. A timed
    /// pause resumes by itself, so it needs the state it was confirmed with. After a change the new end and the runs it skips
    /// are shown again. A pause someone else set meanwhile is never replaced or shortened.
    /// </summary>
    async Task ChoosePause(Snapshot view)
    {
        bool start = !view.Data.Paused;
        bool shorten = false;
        string? choice = null, notice = null;
        for (int round = 0; round < 3; round++)
        {
            var picker = new PausePicker(view);
            picker.Select(choice, shorten);
            string body = (notice == null ? "" : notice + "\n\n") + T("예약, 전원 작업, 단축키와 반복 입력을 중지합니다.\n이미 전달된 요청은 취소하지 못할 수 있습니다.");
            if (!(start ? Dialogs.Confirm(this, T("모두 일시 중지"), body, picker, T("중지"), tone: DialogTone.Question, cancel: T("돌아가기"))
                : picker.CreateDialog(this, notice).Ask())) return;
            var until = picker.Confirmed();
            if (!await ReadyToPause()) return;
            var now = model!;
            if (until == null || now.Data.Version == view.Data.Version) { await FinishPause(until); return; }
            if (start && now.Data.Paused || !start && now.Data is { Paused: true, Until: null })
            {
                Info(T("확인하는 동안 다른 곳에서 중지 상태를 바꿨습니다. 기존 중지를 그대로 두었습니다."));
                return;
            }
            if (!start && !now.Data.Paused)
            {
                Info(NotYet + T("확인하는 동안 자동화가 재개되어 중지 기간을 바꾸지 않았습니다."));
                return;
            }
            shorten = view.Data.Until is { } planned && until < planned;
            (view, choice) = (now, picker.SelectedLabel);
            notice = T("확인하는 동안 설정이나 상태가 바뀌었습니다. 새 종료 시각과 건너뛸 예약을 다시 확인하세요.");
        }
        Info(NotYet + T("설정이 계속 바뀌고 있습니다. 잠시 후 다시 시도하세요."));
    }
    async void StayPausedClick(object sender, RoutedEventArgs e)
    {
        if (CanEdit && vm?.InstallReview == true) await ConfirmStayPaused(null);
    }

    // Both decisions explicitly ask for an open-ended pause. Cancelling the dialog sends nothing.
    async Task ConfirmStayPaused(string? timed)
    {
        if (pausing) return;
        pausing = true;
        try
        {
            string title = timed == null ? T("중지 유지") : T("자동 재개 취소");
            string body = (timed == null ? "" : timed + "\n") + T("직접 재개할 때까지 모든 예약을 중지합니다.");
            if (Confirm(title, body, T("직접 재개할 때까지 중지"), DialogTone.Question, T("돌아가기")) && await ReadyToPause())
                await FinishPause(null);
        }
        finally { pausing = false; }
    }

    /// <summary>Removes the end of a timed pause after its own confirmation.</summary>
    async Task KeepPausing()
    {
        if (pausing) return;
        pausing = true;
        try
        {
            if (await ReadyToPause()) await FinishPause(null);
        }
        finally { pausing = false; }
    }
    /// <summary>A read can fail while the dialog is open, so the state is read again first. A request that cannot be sent always says so.</summary>
    async Task<bool> ReadyToPause()
    {
        await Refresh(true);
        if (CanRefresh && !CanEdit) Info(NotYet + T("중지 요청을 보내지 않았습니다. 서비스 연결과 운영자 권한을 확인한 뒤 다시 시도하세요."));
        return CanRefresh && CanEdit;
    }
    /// <summary>Sends a confirmed pause. Success is visible in the state line, which also shows checks that are still open.</summary>
    async Task FinishPause(DateTimeOffset? until)
    {
        working = true; Controls();
        PauseReply reply;
        try { reply = await Deliver(model!.Data.Version, until); }
        finally { working = false; Controls(); }
        if (!CanRefresh) return;
        var report = PauseReport.Of(reply, connected ? model : null, until);
        // A refused change of an existing pause leaves it in place, so the state alone would hide the refusal.
        if (!report.InPlace) Info(report.Text);
        else if (until != null && reply.Delivery != PauseDelivery.Accepted && model!.Data.Until != until)
            Info(T("중지 기간을 바꾸지 못했습니다. 현재 중지 상태를 확인하세요.") + (reply.Error.Length > 0 ? "\n" + reply.Error : ""));
    }

    /// <summary>
    /// True while closing the window would lose a pause: one that still waits for its confirmation, or one being sent.
    /// The waiting one continues at once. A waiting resume may be dropped because automation then stays paused.
    /// </summary>
    bool HoldsPause()
    {
        if (stopping)
        {
            ShowNote(T("중지 요청을 처리하고 있습니다. 끝난 뒤 창을 닫으세요."));
            return true;
        }
        if (waiting == TrayIntent.Pause)
        {
            if (!following) { deferred = true; intentTimer.Start(); }
            return true;
        }
        if (!pausing) return false;
        ShowNote(T("중지 요청을 처리하고 있습니다. 끝난 뒤 창을 닫으세요."));
        return true;
    }
}
