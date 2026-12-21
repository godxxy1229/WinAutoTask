using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using WinAutoTask.Core;
using WinAutoTask.Windows;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

public partial class MainWindow
{
    partial void UpdateResumeHold(Snapshot? s)
    {
        string text = "";
        if (s?.ResumeWaitingSince is { } since)
        {
            text = T("{0}부터 트레이의 중지 확인을 기다리고 있습니다. 이 PC에서 트레이를 실행하세요.",
                Ui.Local(since, "MM.dd HH:mm"));
            if (s.LastAgentResponse is { } last)
                text += "  " + T("마지막 트레이 응답 {0}", Ui.Local(last, "MM.dd HH:mm:ss"));
        }
        if (ResumeHold.Text == text) return;
        ResumeHold.Text = text;
        ResumeHold.Visibility = VisibleIf(text.Length != 0);
    }

    // Only queried on opening Diagnostics. No WMI, device probing or extra polling.
    void ShowPlatformInfo(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is not true) return;
        using var process = Process.GetCurrentProcess();
        string session = Transport.WTSGetActiveConsoleSessionId() == process.SessionId
            ? T("로컬 콘솔") : T("원격 또는 비활성 세션 · 콘솔 전용 작업 제한");
        string runtime = File.Exists(Path.Combine(AppContext.BaseDirectory, "coreclr.dll")) ? T("앱 전용") : T("공용");
        PlatformInfo.Text = T("Windows 빌드 {0} · OS {1} · 앱 {2}", Environment.OSVersion.Version.Build.ToString(),
            RuntimeInformation.OSArchitecture, RuntimeInformation.ProcessArchitecture) +
            " · " + T(".NET {0} · {1}", Environment.Version, runtime) + "\n" + session + "\n" + DevicePower.Describe();
    }
}

internal static class DevicePower
{
    // SYSTEM_POWER_CAPABILITIES (Windows 10+ winnt.h). Only read the byte fields listed here.
    [StructLayout(LayoutKind.Explicit, Size = 76)]
    struct Capabilities
    {
        [FieldOffset(3)] public byte S1;
        [FieldOffset(4)] public byte S2;
        [FieldOffset(5)] public byte S3;
        [FieldOffset(6)] public byte S4;
        [FieldOffset(8)] public byte HiberFile;
        [FieldOffset(19)] public byte WakeAlarm;
        [FieldOffset(20)] public byte ModernStandby;
        [FieldOffset(22)] public byte HiberFileType;
    }

    [DllImport("powrprof.dll", ExactSpelling = true)]
    static extern byte GetPwrCapabilities(out Capabilities capabilities);

    internal static string Describe()
    {
        try
        {
            if (GetPwrCapabilities(out var caps) == 0) return T("전원 기능 미확인");
            var modes = new List<string>(4);
            if (caps.ModernStandby != 0) modes.Add("Modern Standby");
            if ((caps.S1 | caps.S2 | caps.S3) != 0) modes.Add(T("절전"));
            if (caps.S4 != 0 && caps.HiberFile != 0 && caps.HiberFileType == 2) modes.Add(T("최대 절전"));
            if (caps.WakeAlarm != 0) modes.Add(T("깨우기 타이머"));
            if (modes.Count == 0) return T("전원 기능 미확인");
            return T("Windows 전원 기능") + "  " + string.Join(" · ", modes) + "\n" + T("실제 깨우기 동작은 장비에서 확인하세요.");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return T("전원 기능 미확인");
        }
    }
}
