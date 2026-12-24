using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using WinAutoTask.Core;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

/// <summary>What the tray asked for. Pause never turns into resume, whatever the state is when it is handled.</summary>
internal enum TrayIntent { Pause, Resume }

/// <summary>
/// Pause and resume requests from the tray. A request that arrives while a dialog is open or a change is being saved is
/// kept and announced at once. When the window is free, the service is read again and the confirmation opens one time.
/// Repeated clicks keep one request, the latest one. Nothing here pauses or resumes without the confirmation.
/// </summary>
public partial class MainWindow
{
    TrayIntent? waiting;
    bool pausing, following, deferred;
    int freeTicks;
    // Counts successful reads, so a request is only settled by a state that was read after it arrived.
    long reads, askedAt;
    // Runs only while a request is waiting.
    readonly DispatcherTimer intentTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
    long noteUntil;

    internal TrayIntent? Waiting => waiting;
    static TrayIntent? IntentOf(int command) => command switch { 4 => TrayIntent.Pause, 6 => TrayIntent.Resume, _ => null };
    static string WaitingText(TrayIntent wanted) => wanted == TrayIntent.Pause
        ? T("아직 중지되지 않았습니다. 열린 창을 닫거나 저장이 끝나면 중지 확인을 표시합니다.")
        : T("아직 재개하지 않았습니다. 열린 창을 닫거나 저장이 끝나면 재개 확인을 표시합니다.");
    // IsThreadModal also covers the Windows file pickers, which are not in OwnedWindows.
    bool DialogOpen => !IsEnabled || ComponentDispatcher.IsThreadModal || TopDialog() != null;
    bool IntentBlocked => DialogOpen || working || pausing || previewingResume;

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

    void Follow(TrayIntent wanted)
    {
        HideNote();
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
        if (!IntentBlocked) { ContinueIntent(); return; }
        deferred = true;
        freeTicks = 0;
        ShowWaiting();
        BringForward();
        intentTimer.Start();
    }

    void IntentTick()
    {
        if (waiting is not { } wanted || !CanRefresh) { intentTimer.Stop(); return; }
        if (connected && model != null && reads > askedAt && model.Data.Paused == (wanted == TrayIntent.Pause))
        {
            // Another operator, a schedule or this window already did it.
            waiting = null;
            intentTimer.Stop();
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
            else intentTimer.Stop();
        }
    }

    async Task Apply(TrayIntent wanted)
    {
        bool pause = wanted == TrayIntent.Pause;
        string notYet = pause ? T("아직 중지되지 않았습니다.") + "\n" : "";
        if (!connected || model is not { } view) Info(notYet + T("서비스에 연결된 후 다시 시도하세요."));
        else if (view.Data.Paused == pause) ShowAlready(wanted);
        else if (!CanEdit) Info(notYet + T("현재 작업 상태와 운영자 권한을 확인하세요."));
        else if (pause) await PauseWithPicker();
        else await ResumeWithPreview();
    }

    void ShowAlready(TrayIntent wanted) => ShowNote(wanted == TrayIntent.Pause
        ? T("자동화가 이미 일시 중지되어 있습니다.") : T("자동화가 일시 중지되어 있지 않습니다."));

    void ShowWaiting()
    {
        UpdateStateLine();
        string? text = waiting is { } wanted ? WaitingText(wanted) : null;
        var top = TopDialog();
        for (Window? at = this; at != null; at = at.OwnedWindows.OfType<Window>().LastOrDefault(w => w.IsVisible))
            if (at != this) WaitingStrip.Set(at, at == top ? text : null);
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
        try
        {
            var picker = new PausePicker(view);
            if (!Dialogs.Confirm(this, T("모두 일시 중지"), T("예약, 전원 작업, 단축키와 반복 입력을 중지합니다.\n이미 전달된 요청은 취소하지 못할 수 있습니다."), picker, T("중지"),
                tone: DialogTone.Question, cancel: T("돌아가기"))) return;
            await SendPause(view.Data.Version, picker.Confirmed(), starting: true);
        }
        finally { pausing = false; }
    }

    /// <summary>
    /// Sends a confirmed pause. A read can fail while the dialog is open, so the state is read again first. A request that
    /// cannot be sent always says so. A new pause also needs the settings it was confirmed with. For a pause that is already
    /// in place the service decides about the version, as before.
    /// </summary>
    async Task SendPause(long version, DateTimeOffset? until, bool starting = false)
    {
        await Refresh(true);
        if (!CanRefresh) return;
        string notYet = starting && !(connected && model?.Data.Paused == true) ? T("아직 중지되지 않았습니다.") + "\n" : "";
        if (!CanEdit) Info(notYet + T("중지 요청을 보내지 않았습니다. 서비스 연결과 운영자 권한을 확인한 뒤 다시 시도하세요."));
        else if (starting && model!.Data.Version != version)
            Info(notYet + T("확인하는 동안 설정이나 상태가 바뀌어 중지 요청을 보내지 않았습니다. 현재 상태를 확인하세요."));
        else await Change(new(Operation.Pause) { Version = version, Until = until });
    }

    /// <summary>
    /// True while closing the window would lose a pause: one that still waits for its confirmation, or one being sent.
    /// The waiting one continues at once. A waiting resume may be dropped because automation then stays paused.
    /// </summary>
    bool HoldsPause()
    {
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
