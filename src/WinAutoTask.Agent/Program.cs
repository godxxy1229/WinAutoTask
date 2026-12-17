using System.Diagnostics;
using System.Runtime.InteropServices;
using WinAutoTask.Core;
using WinAutoTask.Windows;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Agent;

static class Program
{
    [STAThread]
    static void Main()
    {
        // Never dispatch interactive jobs with an elevated installer's privileges.
        using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
            if (new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
                return;
        using var mutex = new Mutex(false, @"Local\WinAutoTask.Agent", out bool created);
        if (!created) return;
        I18n.Refresh();
        ApplicationConfiguration.Initialize();
        using var tray = new Tray();
        Application.Run(tray);
    }
}
sealed class Hotkeys : NativeWindow, IDisposable
{
    // Sent to the service as stable source text. It is translated only for local display.
    public const string Failed = "일부 단축키를 등록하지 못했습니다.";
    [DllImport("user32.dll")] static extern bool RegisterHotKey(nint h, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(nint h, int id);
    readonly Dictionary<int, Guid> ids = [];
    public HashSet<Guid> Fired { get; } = [];
    string signature = "";
    public string? Error { get; private set; }
    public Hotkeys() => CreateHandle(new CreateParams { Parent = new IntPtr(-3) });
    public void Update(Schedule[] rules)
    {
        var sig = string.Join(";", rules.Select(r => r.Id + ":" + r.Hotkey));
        if (signature == sig) return;
        foreach (int i in ids.Keys) UnregisterHotKey(Handle, i);
        ids.Clear(); Fired.Clear(); Error = null; signature = sig;
        foreach (var r in rules)
        {
            int[] keys = InputKeys.Chord(r.Hotkey);
            if (keys.Length == 0) { Error = Failed; continue; }
            uint mod = 0x4000;
            foreach (int k in keys) mod |= k switch { 18 => 1u, 17 => 2u, 16 => 4u, 91 => 8u, _ => 0u };
            int id = ids.Count + 1;
            if (RegisterHotKey(Handle, id, mod, (uint)keys[^1])) ids.Add(id, r.Id);
            else Error = Failed;
        }
    }
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x312 && ids.TryGetValue(m.WParam.ToInt32(), out var key)) Fired.Add(key);
        base.WndProc(ref m);
    }
    public void Dispose() { Update([]); DestroyHandle(); }
}
sealed class Tray : ApplicationContext
{
    const string Connecting = "연결 중", Waiting = "응답 대기 중", Disconnected = "서비스 연결 끊김", PausedText = "일시 중지됨", ActiveText = "자동화 사용 중";
    // Jobs whose work is still running count against this limit, including work that outlived its deadline.
    const int MaxRunning = 4, StartupGrace = 45000, ReplyGrace = 15000, LanguagePoll = 2000, ReportTries = 20;
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint FindWindowW(string className, string? windowName);
    readonly NotifyIcon tray = new();
    readonly Dictionary<TrayState, Icon> icons = [];
    readonly System.Windows.Forms.Timer timer = new() { Interval = 600 };
    readonly Hotkeys hotkeys = new();
    readonly Launcher launcher;
    readonly ToolStripMenuItem status = new() { Enabled = false }, home = new(), add = new(), history = new(), settings = new(), toggle = new() { Enabled = false };
    CancellationTokenSource session = new();
    int generation = -1, running;
    bool busy, paused = true, doubleClick, connected;
    string statusKey = Connecting;
    TrayState state = TrayState.Connecting;
    readonly long started = Environment.TickCount64;
    long lastPulse, languageChecked = Environment.TickCount64;
    nint shell;
    // A live process can still have a wedged message loop. Don't count time in system sleep.
    [DllImport("kernel32.dll")] static extern bool QueryUnbiasedInterruptTime(out ulong time);
    static long Awake() => QueryUnbiasedInterruptTime(out ulong ticks) ? (long)(ticks / 10000) : Environment.TickCount64;
    long lastProgress = Awake();
    readonly System.Threading.Timer watchdog;
    readonly RecentSet<Guid> completed = new(4096);
    readonly Queue<(Request Request, int Tries)> reports = new();
    public Tray()
    {
        launcher = new Launcher(() => Notify(T("설정 화면을 열지 못했습니다."), ToolTipIcon.Error));
        var menu = new ContextMenuStrip();
        menu.Items.AddRange([status, home, add, history, settings, new ToolStripSeparator(), toggle]);
        home.Click += (_, _) => launcher.Open("--home");
        add.Click += (_, _) => launcher.Open("--add");
        history.Click += (_, _) => launcher.Open("--history");
        settings.Click += (_, _) => launcher.Open("--settings");
        toggle.Click += (_, _) => launcher.Open("--pause");
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left && !doubleClick) launcher.Open("--home"); };
        tray.MouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left && doubleClick) launcher.Open("--pause"); };
        shell = FindWindowW("Shell_TrayWnd", null);
        Render();
        tray.Visible = true;
        timer.Tick += async (_, _) => await Pulse();
        watchdog = new System.Threading.Timer(_ =>
        {
            if (Awake() - Interlocked.Read(ref lastProgress) > 60000) Environment.Exit(12);
        }, null, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(10));
        timer.Start();
    }
    void Notify(string message, ToolTipIcon icon)
    {
        try { tray.ShowBalloonTip(5000, "WinAutoTask", message, icon); }
        catch (Exception ex) { AgentLog.Note("balloon-failed:" + ex.GetType().Name); }
    }
    static void SetText(ToolStripItem item, string value) { if (item.Text != value) item.Text = value; }
    void Show(string key, TrayState next) { statusKey = key; state = next; Render(); }
    void Render()
    {
        SetText(home, T("홈 열기")); SetText(add, T("새 예약")); SetText(history, T("기록 보기")); SetText(settings, T("설정 열기"));
        SetText(toggle, paused ? T("자동화 재개") : T("모두 일시 중지"));
        SetText(status, T(statusKey));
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
    void Invalidate()
    {
        session.Cancel(); session.Dispose(); session = new();
        hotkeys.Update([]);
    }
    readonly CancellationTokenSource stopWatching = new();
    bool watching;
    async Task Watch(long observed)
    {
        if(watching || stopWatching.IsCancellationRequested)return;
        watching=true;
        try
        {
            while(!stopWatching.IsCancellationRequested && connected)
            {
                var reply=await Transport.Call(new(Operation.Watch){Version=observed},false,9000,stopWatching.Token);
                if(stopWatching.IsCancellationRequested || reply.Error!=null)return;
                if(reply.Signal!=observed)await Pulse();
                observed=reply.Signal;
            }
        }
        catch(Exception e)
        { AgentLog.Note("watch:"+e.GetType().Name); }
        finally{watching=false;}
    }
    async Task Pulse()
    {
        if (busy) return;
        busy = true;
        try
        {
            launcher.Tick();
            RefreshLanguage();
            RestoreTrayIcon();
            var info = SessionActions.Read(hotkeys.Error);
            var req = new Request(Operation.Pulse) { Session = info, Keys = hotkeys.Fired.ToArray(), Version = generation };
            var reply = await Transport.Call(req, false, 2000);
            if (reply.Error == "권한 없음")
            {
                Invalidate();
                connected = toggle.Enabled = false;
                Show("권한 없음", TrayState.Warning);
                timer.Interval = 3000;
                AgentLog.Note("pulse-denied");
                return;
            }
            if (reply.Error != null) throw new IOException();
            hotkeys.Fired.ExceptWith(req.Keys!);
            connected = true;
            lastPulse = Environment.TickCount64;
            if (generation != reply.Generation || paused != reply.Paused || info.Locked) Invalidate();
            paused = reply.Paused; generation = reply.Generation; doubleClick = reply.DoubleClick;
            toggle.Enabled = reply.CanEdit;
            hotkeys.Update(info.Locked ? [] : reply.Hotkeys ?? []);
            timer.Interval=reply.FastPulse?500:1500;
            _=Watch(reply.Signal);
            if (paused) Show(PausedText, TrayState.Paused);
            else if(reply.MonitorOnly) Show("복구 후 모니터 예약만 실행",TrayState.Warning);
            else if (hotkeys.Error is { } error) Show(error, TrayState.Warning);
            else Show(ActiveText, TrayState.Active);
            foreach (var job in reply.Jobs ?? [])
            {
                if (paused || info.Locked || job.Generation != generation || !completed.Add(job.Token)) continue;
                _ = Handle(job, session.Token);
            }
            await RetryReport();
        }
        catch (Exception ex)
        {
            Invalidate();
            toggle.Enabled = false;
            long now = Environment.TickCount64;
            if (!connected && now - started < StartupGrace) Show(Connecting, TrayState.Connecting);
            else if (connected && now - lastPulse < ReplyGrace) Show(Waiting, TrayState.Connecting);
            else Show(Disconnected, TrayState.Offline);
            AgentLog.Note("pulse-failed:" + ex.GetType().Name);
        }
        finally { Interlocked.Exchange(ref lastProgress, Awake()); busy = false; }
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
            AgentLog.Note("report-retry-failed:" + ex.GetType().Name);
        }
    }
    async Task Handle(Dispatch d, CancellationToken sessionToken)
    {
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
        bool handedOff = false, started = false;
        Request req = new(Operation.Report) { Token = d.Token };
        try
        {
            if (d.Early) { Notify(T("{0} 10분 전입니다.", T(d.Rule.Label)), ToolTipIcon.Warning); return; }
            if (d.Prompt)
            {
                var decision = await Countdown.ShowAsync(d, sessionToken);
                req = decision == DialogResult.Abort ? req with { Result = Result.Skip(AgentMessages.Pause) }
                    : decision == DialogResult.Cancel ? req with { Result = Result.Skip(AgentMessages.Cancel) }
                    : new Request(Operation.Confirm) { Token = d.Token, Defer = decision == DialogResult.Retry };
            }
            else
            {
                var left = d.Expires - DateTimeOffset.UtcNow;
                if (left <= TimeSpan.Zero) throw new TimeoutException();
                lifetime.CancelAfter(left);
                if (d.Rule.Action == ActionKind.Notice)
                {
                    Notify(d.Rule.Value, ToolTipIcon.Info);
                    req = req with { Result = Result.Ok(AgentMessages.Notification) };
                }
                else if (Interlocked.Increment(ref running) > MaxRunning)
                {
                    Interlocked.Decrement(ref running);
                    req = req with { Result = Result.Skip(AgentMessages.Busy) };
                    AgentLog.Note("job-saturated");
                }
                else
                {
                    // The work keeps its token source until it really ends, so a late COM or UAC return cannot touch a disposed source.
                    var source = lifetime;
                    handedOff = started = true;
                    var work = Task.Run(() => SessionActions.Execute(d.Rule, source.Token));
                    _ = work.ContinueWith(t =>
                    {
                        if (t.Exception != null && !source.IsCancellationRequested) AgentLog.Note("job-late-error:" + t.Exception.InnerException?.GetType().Name);
                        Interlocked.Decrement(ref running);
                        source.Dispose();
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    req = req with { Result = await work.WaitAsync(source.Token) };
                }
            }
        }
        catch (OperationCanceledException)
        {
            string reason = sessionToken.IsCancellationRequested ? AgentMessages.Pause : AgentMessages.Timeout;
            req = req with { Result = started ? Result.Unknown(reason) : Result.Skip(reason) };
            AgentLog.Note("job-cancelled:" + d.Rule.Action + (started ? ":started" : ":waiting"));
        }
        catch (TimeoutException) { req = req with { Result = Result.Skip(AgentMessages.Timeout) }; }
        catch (Exception ex)
        {
            req = req with { Result = Outcomes.From(ex) };
            AgentLog.Note("job-failed:" + d.Rule.Action + ":" + ex.GetType().Name);
        }
        finally { if (!handedOff) lifetime.Dispose(); }
        try { await Transport.Call(req); }
        catch (Exception ex)
        {
            if (req.Op == Operation.Report && reports.Count < 64) reports.Enqueue((req, 0));
            AgentLog.Note("report-failed:" + ex.GetType().Name);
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
static class Countdown
{
    public static async Task<DialogResult> ShowAsync(Dispatch job, CancellationToken ct)
    {
        using var font = new Font(I18n.IsKorean ? "Malgun Gothic" : "Segoe UI", 12);
        using var form = new Form
        {
            Text = T("WinAutoTask · 전원 예약"),
            StartPosition = FormStartPosition.CenterScreen,
            TopMost = true,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ClientSize = new Size(440, 185),
            Padding = new Padding(18),
            AutoScaleMode = AutoScaleMode.Dpi
        };
        var label = new Label { Dock = DockStyle.Fill, Font = font, TextAlign = ContentAlignment.MiddleCenter };
        var row = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48, FlowDirection = FlowDirection.RightToLeft };
        var cancel = new Button { Text = T("이번 예약 취소"), AutoSize = true, MinimumSize = new Size(150, 40) };
        var defer = new Button { Text = T("10분 연기"), AutoSize = true, MinimumSize = new Size(120, 40), Enabled = !job.Deferred };
        row.Controls.AddRange([cancel, defer]); form.Controls.Add(label); form.Controls.Add(row);
        form.CancelButton = cancel;
        var done = new TaskCompletionSource<DialogResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        cancel.Click += (_, _) => done.TrySetResult(DialogResult.Cancel);
        defer.Click += (_, _) => done.TrySetResult(DialogResult.Retry);
        form.FormClosed += (_, _) => done.TrySetResult(DialogResult.Cancel);
        string action = T(job.Rule.Label);
        form.Show(); cancel.Focus();
        while (!done.Task.IsCompleted)
        {
            if (ct.IsCancellationRequested || !SessionActions.Available) return DialogResult.Abort;
            var seconds = (int)Math.Ceiling((job.Expires - DateTimeOffset.UtcNow).TotalSeconds);
            if (seconds <= 0) return DialogResult.OK;
            string message = T("{0}초 후 {1} 예정입니다.\n현재 작업을 저장하세요.", seconds, action);
            if (label.Text != message) label.Text = message;
            await Task.Delay(150);
        }
        return await done.Task;
    }
}
