using System.Diagnostics;
using System.Runtime.InteropServices;
using WinAutoTask.Core;
using WinAutoTask.Windows;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Agent;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        // Offline countdown check. No mutex, tray, service connection or device action.
        if (args is ["--check-countdown", ..])
        {
            ApplicationConfiguration.Initialize();
            return CountdownCheck.Run();
        }
        // Never dispatch interactive jobs with an elevated installer's privileges.
        using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
            if (new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
                return AgentExit.Elevated;
        using var mutex = new Mutex(false, @"Local\WinAutoTask.Agent", out bool created);
        if (!created) return 0;
        I18n.Refresh();
        ApplicationConfiguration.Initialize();
        using var tray = new Tray();
        Application.Run(tray);
        return 0;
    }
}
sealed class Hotkeys : NativeWindow, IDisposable
{
    // Sent to the service as stable source text. It is translated only for local display.
    public const string Failed = "일부 단축키를 등록하지 못했습니다.";
    [DllImport("user32.dll")] static extern bool RegisterHotKey(nint h, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(nint h, int id);
    [DllImport("user32.dll")] static extern uint GetMessageTime();
    [DllImport("user32.dll")] static extern nint RegisterSuspendResumeNotification(nint window, uint flags);
    [DllImport("user32.dll")] static extern bool UnregisterSuspendResumeNotification(nint registration);
    [DllImport("wtsapi32.dll")] static extern bool WTSRegisterSessionNotification(nint window, uint flags);
    [DllImport("wtsapi32.dll")] static extern bool WTSUnRegisterSessionNotification(nint window);
    readonly nint power;
    readonly bool sessionChanges;
    readonly HotkeyBindings bindings;
    public string? Error => bindings.Incomplete ? Failed : null;
    readonly Action<Schedule> arrived;
    readonly Action sessionChanged;
    // arrived is raised on the UI thread as soon as a registered key is pressed.
    public Hotkeys(Action<Schedule> arrived, Action sessionChanged)
    {
        this.arrived = arrived;
        this.sessionChanged = sessionChanged;
        CreateHandle(new CreateParams { Parent = new IntPtr(-3) });
        bindings = new((id, modifiers, key) => RegisterHotKey(Handle, id, modifiers, key), id => UnregisterHotKey(Handle, id));
        // A short lock or suspend can fit between two unlocked pulses. Reuse the message-only window.
        sessionChanges = WTSRegisterSessionNotification(Handle, 0); // This session only.
        power = RegisterSuspendResumeNotification(Handle, 0);
        if (!sessionChanges) AgentLog.Note("hotkey-session-notifications-unavailable");
        if (power == 0) AgentLog.Note("hotkey-power-notifications-unavailable");
    }
    // Called on every pulse. Unchanged schedules keep their registration, and failed ones are retried at limited intervals.
    public void Update(Schedule[] rules)
    {
        var now = Tray.HotkeyNow;
        bindings.Observe(now);
        bindings.Update(rules, now.Uptime);
    }
    public HotkeyPress[] Take(bool locked, bool includeTime)
    {
        var now = Tray.HotkeyNow;
        bindings.Observe(now);
        return bindings.Take(now.Uptime, locked, includeTime);
    }
    public HotkeyBindings.Delivery? Collect(Schedule rule) => bindings.Collect(rule, Tray.HotkeyNow);
    public void Discard() => bindings.Discard(SessionActions.Uptime);
    public void RetryUndelivered() => bindings.RetryUndelivered();
    protected override void WndProc(ref Message m)
    {
        const int SessionChange = 0x02B1, PowerBroadcast = 0x0218, Hotkey = 0x0312;
        const int Suspend = 4, ResumeCritical = 6, Resume = 7, ResumeAutomatic = 18;
        if (m.Msg == SessionChange || m.Msg == PowerBroadcast && m.WParam is Suspend or ResumeCritical or Resume or ResumeAutomatic)
        {
            Discard();
            sessionChanged();
        }
        else if (m.Msg == Hotkey)
        {
            var now = Tray.HotkeyNow;
            bindings.Observe(now);
            if (bindings.Press(m.WParam.ToInt32(), now.Uptime, GetMessageTime()) is { } rule) arrived(rule);
        }
        base.WndProc(ref m);
    }
    public void Dispose()
    {
        if (power != 0) UnregisterSuspendResumeNotification(power);
        if (sessionChanges) WTSUnRegisterSessionNotification(Handle);
        Update([]);
        DestroyHandle();
    }
}
sealed class Tray : ApplicationContext
{
    const string Connecting = "연결 중", Waiting = "응답 대기 중", Disconnected = "서비스 연결 끊김", PausedText = "일시 중지됨", ActiveText = "자동화 사용 중";
    // Jobs whose work is still running count against this limit, including work that outlived its deadline.
    const int MaxRunning = 4, StartupGrace = 45000, ReplyGrace = 15000, LanguagePoll = 2000, ReportTries = 20;
    // Work stops this long before the service deadline so a late result still reaches the service.
    // A notice waits this long for the shell to report the banner on screen.
    // A balloon without a show event is assumed gone after LateShowMs. Suppressed banners go to the notification center unshown.
    const int ReportMarginMs = 1000, NoticeWaitMs = 5000, LateShowMs = 120000, MaxUnshown = 32;
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint FindWindowW(string className, string? windowName);
    readonly NotifyIcon tray = new();
    readonly Dictionary<TrayState, Icon> icons = [];
    readonly System.Windows.Forms.Timer timer = new() { Interval = 600 };
    readonly Hotkeys hotkeys;
    readonly DisplayRequests displays = new();
    readonly HotkeyCache bindingCache = new();
    readonly Launcher launcher;
    readonly SerialRequests pulses;
    readonly LinkMonitor link = new("pulse"), watchLink = new("watch");
    readonly ToolStripMenuItem status = new() { Enabled = false }, home = new(), add = new(), history = new(), settings = new(), toggle = new() { Enabled = false };
    CancellationTokenSource session = new();
    int generation = -1, running, runningScreens;
    // A blocked DDC call retains its slot until it actually returns. Keep that
    // bounded pool separate so other desktop work does not compete for it.
    bool TryEnter(Schedule rule) => rule.Display != null
        ? Interlocked.Increment(ref runningScreens) <= DisplayTargets.MaxScreens
        : Interlocked.Increment(ref running) <= MaxRunning;
    void Leave(Schedule rule)
    {
        if (rule.Display != null) Interlocked.Decrement(ref runningScreens);
        else Interlocked.Decrement(ref running);
    }
    bool paused = true, doubleClick, connected;
    string statusKey = Connecting;
    // A stable service text for a condition that needs attention, such as a protective stop or a clock rollback.
    // It replaces the paused look. The pause command is replaced only while automation is held.
    string? alert;
    TrayState state = TrayState.Connecting;
    (string?, TrayState, bool, bool, bool) rendered;
    readonly long started = Environment.TickCount64;
    long lastPulse, languageChecked = Environment.TickCount64;
    nint shell;
    // A live process can still have a wedged message loop. Don't count time in system sleep.
    [DllImport("kernel32.dll")] static extern bool QueryUnbiasedInterruptTime(out ulong time);
    static long Awake() => QueryUnbiasedInterruptTime(out ulong ticks) ? (long)(ticks / 10000) : Environment.TickCount64;
    internal static HotkeyClock HotkeyNow => new(SessionActions.Uptime, Awake());
    long lastProgress = Awake();
    readonly System.Threading.Timer watchdog;
    readonly RecentSet<Guid> completed = new(4096);
    readonly Queue<(Request Request, int Tries)> reports = new();
    // UI thread only. NIN_BALLOONSHOW does not say which balloon it belongs to, and Windows shows a balloon at most once.
    // unshown keeps the request time of each recent balloon that has no show event yet. A show event confirms the newest
    // balloon only when it is the last one left, which proves it was shown even if the event itself was an older balloon's.
    // Notices with a report take turns so a second notice does not cut the first one's wait short.
    TaskCompletionSource<bool>? shown;
    readonly List<long> unshown = [];
    long blindUntil;
    readonly SemaphoreSlim noticeTurn = new(1, 1);
    public Tray()
    {
        pulses = new(Pulse, () => retryWatch && !stopWatching.IsCancellationRequested);
        hotkeys = new(rule =>
        {
            // An ON key can arrive while an unrelated pulse is still in flight.
            if (rule.Action == ActionKind.MonitorOn) displays.ObserveOn(rule.Display);
            RequestPulse(true);
        }, () =>
        {
            StopSessionWork();
            SessionActions.ResetIdle();
        });
        launcher = new Launcher(() => Notify(T("설정 화면을 열지 못했습니다."), ToolTipIcon.Error));
        var menu = new ContextMenuStrip();
        menu.Items.AddRange([status, home, add, history, settings, new ToolStripSeparator(), toggle]);
        // Opening the menu while disconnected retries at once.
        menu.Opening += (_, _) => { if (link.Failures > 0) { link.Hurry(); RequestPulse(false); } };
        home.Click += (_, _) => launcher.Open(DesktopCommand.Home);
        add.Click += (_, _) => launcher.Open(DesktopCommand.Add);
        history.Click += (_, _) => launcher.Open(DesktopCommand.History);
        settings.Click += (_, _) => launcher.Open(DesktopCommand.Settings);
        toggle.Click += (_, _) => launcher.Open(ToggleCommand);
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left && !doubleClick) launcher.Open(DesktopCommand.Home); };
        tray.MouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left && doubleClick) launcher.Open(ToggleCommand); };
        tray.BalloonTipShown += (_, _) => BalloonShown();
        shell = FindWindowW("Shell_TrayWnd", null);
        Render();
        tray.Visible = true;
        timer.Tick += (_, _) => RequestPulse(false);
        watchdog = new System.Threading.Timer(_ =>
        {
            if (Awake() - Interlocked.Read(ref lastProgress) > 60000) Environment.Exit(12);
        }, null, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(10));
        timer.Start();
    }
    // While the service holds automation with an alert, resuming is not the next step. Checking the cause is.
    // An alert while automation still runs, such as a failed backup, keeps the pause command.
    bool Held => alert != null && paused;
    string ToggleCommand => DesktopCommand.Toggle(paused, Held);
    void PruneUnshown(long now)
    {
        int old = 0;
        while (old < unshown.Count && now - unshown[old] > LateShowMs) old++;
        if (old > 0) unshown.RemoveRange(0, old);
    }
    void BalloonShown()
    {
        long now = Environment.TickCount64;
        PruneUnshown(now);
        if (unshown.Count == 0) return;
        unshown.RemoveAt(0);
        if (unshown.Count == 0 && now >= blindUntil) { shown?.TrySetResult(true); shown = null; }
        else AgentLog.Note("balloon-show-unattributed");
    }
    // Returns a task that becomes true when the shell displays this balloon, or null when Windows could not take the request.
    // A newer balloon ends the wait for the previous one, which then stays unconfirmed.
    Task<bool>? Notify(string message, ToolTipIcon icon, Func<bool>? canShow = null)
    {
        if (FindWindowW("Shell_TrayWnd", null) == 0) { AgentLog.Note("balloon-no-shell"); return null; }
        if (canShow != null && !canShow()) return null;
        shown?.TrySetResult(false);
        shown = null;
        long now = Environment.TickCount64;
        PruneUnshown(now);
        // Past the cap the oldest entry is dropped, so no show event is trusted until that entry would have expired.
        if (unshown.Count >= MaxUnshown) { unshown.RemoveAt(0); blindUntil = now + LateShowMs; }
        // Counted before the call in case the shell reports the show while ShowBalloonTip is still running.
        unshown.Add(now);
        var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        shown = waiter;
        try { tray.ShowBalloonTip(5000, "WinAutoTask", message, icon); }
        catch (Exception ex)
        {
            // WinForms validates its arguments before calling the shell, so nothing was requested.
            unshown.RemoveAt(unshown.Count - 1);
            shown = null;
            AgentLog.Note("balloon-failed:" + ex.GetType().Name);
            return null;
        }
        return waiter.Task;
    }
    // Reported as shown only after the shell raises BalloonTipShown. Focus assist and full-screen apps suppress that event.
    async Task<Result> ShowNotice(string message, ActionGuard guard)
    {
        var ct = guard.Token;
        await noticeTurn.WaitAsync(ct);
        try
        {
            Result? stopped = null;
            if (Notify(message, ToolTipIcon.Info, () => (stopped = guard.Begin()) == null) is not { } visible)
                return stopped ?? AgentMessages.Notice(false, false);
            try { await visible.WaitAsync(TimeSpan.FromMilliseconds(NoticeWaitMs), ct); }
            catch (TimeoutException) { }
            catch (OperationCanceledException) { }
            // A show event handled between the timeout and this line still counts. The balloon stays in unshown otherwise.
            if (shown?.Task == visible) { shown.TrySetResult(false); shown = null; }
            bool seen = visible.IsCompletedSuccessfully && visible.Result;
            if (!seen) AgentLog.Note("notice-unconfirmed");
            return AgentMessages.Notice(true, seen);
        }
        finally { noticeTurn.Release(); }
    }
    static void SetText(ToolStripItem item, string value) { if (item.Text != value) item.Text = value; }
    void Show(string key, TrayState next) { statusKey = key; state = next; Render(); }
    // Runs on every pulse. It returns at once unless the status, the menu state or the language changed.
    void Render()
    {
        var view = (statusKey, state, paused, Held, I18n.IsKorean);
        if (rendered.Equals(view)) return;
        rendered = view;
        SetText(home, T("홈 열기")); SetText(add, T("새 예약")); SetText(history, T("기록 보기")); SetText(settings, T("설정 열기"));
        SetText(toggle, Held ? T("상태 확인") : paused ? T("자동화 재개") : T("모두 일시 중지"));
        // Service alerts are stable source texts, so they go through the same decoding as history reasons.
        SetText(status, I18n.Text(statusKey));
        string tip = "WinAutoTask · " + status.Text;
        tip = tip.Length > 127 ? tip[..127] : tip;
        if (tray.Text != tip) tray.Text = tip;
        if (!icons.TryGetValue(state, out var icon)) icons[state] = icon = TrayArt.Create(state, SystemInformation.SmallIconSize.Width);
        if (!ReferenceEquals(tray.Icon, icon)) tray.Icon = icon;
    }
    // Applies a language change saved by the settings window without restarting the agent.
    void RefreshLanguage()
    {
        long now = Environment.TickCount64;
        if (now - languageChecked < LanguagePoll) return;
        languageChecked = now;
        I18n.Refresh();
    }
    // Explorer may start after the agent or restart later. Re-add the icon when the taskbar window changes.
    void RestoreTrayIcon()
    {
        var current = FindWindowW("Shell_TrayWnd", null);
        if (current == 0 || current == shell) return;
        shell = current;
        tray.Visible = false;
        tray.Visible = true;
        AgentLog.Note("tray-restored");
    }
    void StopSessionWork()
    {
        session.Cancel(); session.Dispose(); session = new();
    }
    void Invalidate()
    {
        hotkeys.Discard();
        StopSessionWork();
        bindingCache.Clear();
        hotkeys.Update([]);
    }
    readonly CancellationTokenSource stopWatching = new();
    bool watching;
    async Task Watch(long observed)
    {
        if(watching || stopWatching.IsCancellationRequested || Awake()<watchLink.NextTry)return;
        watching=true;
        try
        {
            while(!stopWatching.IsCancellationRequested && connected)
            {
                var reply=await Transport.Call(new(Operation.Watch){Version=observed},false,9000,stopWatching.Token);
                if(stopWatching.IsCancellationRequested)return;
                if(reply.Error!=null){Write(watchLink.Fail("reply-error",Awake()));return;}
                Write(watchLink.Recover(Awake(),out _));
                if(reply.Signal!=observed)await pulses.Request(true, watchSignal: true);
                observed=reply.Signal;
            }
        }
        catch(Exception) when(stopWatching.IsCancellationRequested){}
        catch(Exception e)
        { Write(watchLink.Fail(CallFault.Describe(e),Awake())); }
        finally{watching=false;}
    }
    static void Write(string? line) { if (line != null) AgentLog.Write(line); }
    // follow asks for one more pulse right after a request that is already running.
    async void RequestPulse(bool follow) => await pulses.Request(follow);
    // Runs through pulses only, never twice at the same time. Returns false when the service did not give a usable reply.
    bool retryWatch;
    async Task<bool> Pulse()
    {
        retryWatch = false;
        HotkeyPress[] pressed = [];
        try
        {
            RefreshLanguage();
            RestoreTrayIcon();
            // A failed connection attempt polls the pipe for up to 1.6 seconds. Once disconnected, ask Windows for the
            // service state first, which is cheap enough to keep a restarted service from waiting for the tray.
            if (link.Failures > 1)
            {
                int service = Transport.ServicePid();
                bool due = link.Due(service, Awake());
                if (service <= 0) { Lost("service-stopped", false); return false; }
                if (!due) { ShowLost(); return false; }
            }
            // A lock and unlock can both occur before the pulse returns.
            var sessionToken = session.Token;
            var pulseClock = HotkeyNow;
            var info = SessionActions.Read(hotkeys.Error);
            if (info.Locked) Invalidate();
            pressed = hotkeys.Take(info.Locked, bindingCache.SupportsTicks);
            var req = new Request(Operation.Pulse) { Session = bindingCache.ForPulse(info), Pressed = pressed.Length > 0 ? pressed : null,
                Version = generation, Token = bindingCache.Version };
            var reply = await Transport.Call(req, false, 2000);
            if (reply.Error != null && reply.Error != "권한 없음") { Lost("reply-error", false); return false; }
            if (link.Failures > 0) watchLink.Hurry();
            Write(link.Recover(Awake(), out bool announce));
            if (reply.Error == "권한 없음")
            {
                Invalidate();
                connected = toggle.Enabled = false;
                alert = null;
                Show("권한 없음", TrayState.Warning);
                timer.Interval = 3000;
                AgentLog.Note("pulse-denied");
                return true;
            }
            connected = true;
            lastPulse = Environment.TickCount64;
            if (generation != reply.Generation || !paused && reply.Paused) Invalidate();
            else if (bindingCache.Version != Guid.Empty && reply.HotkeyVersion != bindingCache.Version)
            {
                hotkeys.Discard(); // A wake, service replacement or new sign-in can preserve the same rules.
                StopSessionWork();
            }
            paused = reply.Paused; generation = reply.Generation; doubleClick = reply.DoubleClick;
            alert = string.IsNullOrWhiteSpace(reply.Alert) ? null : reply.Alert;
            // Anyone may open the status page while automation is held. Pausing and resuming stay with operators.
            toggle.Enabled = Held || reply.CanEdit;
            hotkeys.Update(bindingCache.Resolve(reply, info.Locked));
            timer.Interval=reply.FastPulse?500:1500;
            _=Watch(reply.Signal);
            if (alert != null) Show(alert, TrayState.Warning);
            else if (paused) Show(PausedText, TrayState.Paused);
            else if(reply.MonitorOnly) Show("복구 후 모니터 예약만 실행",TrayState.Warning);
            else if (hotkeys.Error is { } error) Show(error, TrayState.Warning);
            else Show(ActiveText, TrayState.Active);
            var jobs = reply.Jobs ?? [];
            // A second balloon would hide whether a scheduled notice was shown, so arriving work leaves this one out.
            if (announce && jobs.Length == 0) _ = Notify(T("서비스와 다시 연결되었습니다."), ToolTipIcon.Info);
            foreach (var job in jobs)
            {
                if (paused || info.Locked || job.Generation != generation || !completed.Add(job.Token)) continue;
                _ = Handle(job, sessionToken, info.InputEpoch, pulseClock);
            }
            await RetryReport();
            return true;
        }
        catch (Exception ex)
        {
            // A missed pause must not leave input automation running. Keep only the
            // registrations until the fast retry so a transient timeout avoids hotkey churn.
            bool tolerate = connected && link.Failures == 0 && CallFault.TimedOut(ex);
            retryWatch = tolerate;
            Lost(CallFault.Describe(ex), tolerate);
            if (tolerate && pressed.Length > 0)
            {
                // A press that may have been received is never sent again, because it could run twice.
                if (CallFault.Undelivered(ex)) hotkeys.RetryUndelivered();
                else AgentLog.Note("hotkey-unconfirmed");
            }
            return false;
        }
        finally { Interlocked.Exchange(ref lastProgress, Awake()); }
    }
    void Lost(string what, bool tolerate)
    {
        long now = Awake();
        Write(link.Fail(what, now));
        timer.Interval = link.Interval(now, timer.Interval);
        // Keep the registration ID with an undelivered retry. A restarted
        // service will reject that ID and send the complete set again.
        if (tolerate) { StopSessionWork(); return; }
        Invalidate();
        toggle.Enabled = false;
        alert = null;
        ShowLost();
    }
    void ShowLost()
    {
        long now = Environment.TickCount64;
        if (!connected && now - started < StartupGrace) Show(Connecting, TrayState.Connecting);
        else if (connected && now - lastPulse < ReplyGrace) Show(Waiting, TrayState.Connecting);
        // The health check knows more about a stopped service than this lost connection does.
        else Show(HealthNotice.Load()?.Summary(Transport.ServicePid() > 0, DateTimeOffset.Now) ?? Disconnected, TrayState.Offline);
        if (link.Alert(Awake()))
            _ = Notify(T("서비스와 연결이 끊겨 예약이 실행되지 않을 수 있습니다. 자동으로 다시 연결하고 있습니다."), ToolTipIcon.Warning);
    }
    // A failed retry must not be treated as a lost service connection.
    async Task RetryReport()
    {
        if (!reports.TryDequeue(out var item)) return;
        try { await Transport.Call(item.Request, false, 1500); }
        catch (Exception ex)
        {
            if (item.Tries + 1 < ReportTries) reports.Enqueue((item.Request, item.Tries + 1));
            else AgentLog.Note("report-dropped");
            AgentLog.Note("report-retry-failed:" + CallFault.Describe(ex));
        }
    }
    async Task Handle(Dispatch d, CancellationToken sessionToken, string inputEpoch, HotkeyClock pulseClock)
    {
        bool Available() => !sessionToken.IsCancellationRequested && SessionActions.Available && !HotkeyNow.CrossedWake(pulseClock);
        bool SameInput() => SessionActions.SameInput(inputEpoch);
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
        bool handedOff = false;
        ActionGuard? guard = null;
        Result Interrupted(Result unsent) => guard?.Interrupted(unsent) ?? unsent;
        Request req = new(Operation.Report) { Token = d.Token };
        try
        {
            if (d.Early)
            {
                _ = Notify(T("{0} 10분 전입니다.", T(d.Rule.Label)), ToolTipIcon.Warning,
                    () => Available() && DateTimeOffset.UtcNow < d.Expires);
                return;
            }
            sessionToken.ThrowIfCancellationRequested();
            var key = d.Rule.Trigger == Trigger.Hotkey ? hotkeys.Collect(d.Rule) : null;
            if (d.Rule.Trigger == Trigger.Hotkey && key == null)
                req = req with { Result = Result.Skip(AgentMessages.Invalid) };
            else if (d.Prompt)
            {
                var decision = await Countdown.ShowAsync(d, sessionToken, Available);
                // The service never runs a power action without a confirmation, so this holds even if the report is lost.
                if (decision == DialogResult.Cancel)
                    _ = Notify(T("‘{0}’ 예약의 이번 실행을 취소했습니다. 예약 자체는 그대로 유지됩니다.", T(d.Rule.Label)), ToolTipIcon.Info, Available);
                if (decision is not (DialogResult.OK or DialogResult.Retry))
                    req = req with { Result = Result.Skip(decision == DialogResult.Cancel ? AgentMessages.Cancel : AgentMessages.Pause) };
                else
                {
                    // Expires is the countdown target. The service accepts OK for two seconds after it.
                    bool defer = decision == DialogResult.Retry;
                    var confirm = new ActionGuard(sessionToken, defer ? d.Expires : d.Expires.AddSeconds(2), Available,
                        !defer && d.Rule.Trigger == Trigger.Idle ? SameInput : null);
                    req = confirm.Check() is { } stopped ? req with { Result = stopped }
                        : new Request(Operation.Confirm) { Token = d.Token, Defer = defer };
                }
            }
            else
            {
                var deadline = d.Expires.AddMilliseconds(-ReportMarginMs);
                var left = deadline - DateTimeOffset.UtcNow;
                if (left <= TimeSpan.Zero) throw new TimeoutException();
                lifetime.CancelAfter(left);
                var token = lifetime.Token;
                // OFF has its own input check, including the recovery boundary.
                guard = new(token, deadline, Available,
                    d.Rule.Trigger == Trigger.Idle && d.Rule.Action != ActionKind.MonitorOff ? SameInput : null,
                    key == null ? null : () => key.Current(HotkeyNow));
                using var off = d.Rule.Monitor ? displays.Begin(d, inputEpoch) : null;
                if (d.Rule.Action == ActionKind.Notice)
                    req = req with { Result = await ShowNotice(d.Rule.Value, guard) };
                else if (!TryEnter(d.Rule))
                {
                    Leave(d.Rule);
                    req = req with { Result = Result.Skip(AgentMessages.Busy) };
                    AgentLog.Note("job-saturated");
                }
                else
                {
                    // The work keeps its token source until it really ends, so a late COM or UAC return cannot touch a disposed source.
                    var source = lifetime;
                    var work = Task.Run(() => SessionActions.Execute(d.Rule, guard, off));
                    handedOff = true;
                    _ = work.ContinueWith(t =>
                    {
                        if (t.Exception != null && !source.IsCancellationRequested) AgentLog.Note("job-late-error:" + t.Exception.InnerException?.GetType().Name);
                        Leave(d.Rule);
                        source.Dispose();
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    req = req with { Result = await work.WaitAsync(token) };
                }
            }
        }
        catch (OperationCanceledException)
        {
            string reason = sessionToken.IsCancellationRequested ? AgentMessages.Pause : AgentMessages.Timeout;
            var result = Interrupted(Result.Skip(reason));
            req = req with { Result = result };
            AgentLog.Note("job-cancelled:" + d.Rule.Action + (result.Sent ? ":started" : ":waiting"));
        }
        catch (TimeoutException) { req = req with { Result = Interrupted(Result.Skip(AgentMessages.Timeout)) }; }
        catch (Exception ex)
        {
            req = req with { Result = Interrupted(Outcomes.From(ex)) };
            AgentLog.Note("job-failed:" + d.Rule.Action + ":" + ex.GetType().Name);
        }
        finally { if (!handedOff) lifetime.Dispose(); }
        // Only reports may outlive the session. Never retry a confirmation.
        try { await Transport.Call(req, ct: req.Op == Operation.Confirm ? sessionToken : default); }
        catch (Exception ex)
        {
            if (req.Op == Operation.Report && reports.Count < 64) reports.Enqueue((req, 0));
            AgentLog.Note("report-failed:" + CallFault.Describe(ex));
        }
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            stopWatching.Cancel(); stopWatching.Dispose();
            watchdog.Dispose(); timer.Dispose(); session.Cancel(); session.Dispose(); hotkeys.Dispose(); launcher.Dispose();
            tray.Visible = false; tray.ContextMenuStrip?.Dispose(); tray.Dispose();
            foreach (var icon in icons.Values) icon.Dispose();
            icons.Clear();
        }
        base.Dispose(disposing);
    }
}
