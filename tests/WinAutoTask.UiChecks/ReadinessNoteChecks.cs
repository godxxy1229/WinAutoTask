using System.Windows;
using System.Windows.Automation;
using WinAutoTask.Core;
using WinAutoTask.Desktop;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.UiChecks;

partial class Program
{
    /// <summary>Warnings in the editor, the import review and the resume text. Synthetic data only, nothing is saved or run.</summary>
    static void CheckReadinessNotes(Snapshot view)
    {
        static Editor Open(State state)
        {
            var editor = new Editor(null, state, true) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
                ShowActivated = false, ShowInTaskbar = false };
            editor.Show();
            editor.UpdateLayout();
            return editor;
        }
        // A new schedule turns every screen off in about ten minutes. Close to midnight that is tomorrow.
        var running = new State { Paused = false };
        var editor = Open(running);
        try
        {
            string time = editor.Read().Time.ToString("HH:mm", Ui.Culture);
            if (!editor.SoonNotice.IsVisible || editor.SoonNotice.Text != T("오늘 {0}에 모든 화면을 끕니다", time) &&
                editor.SoonNotice.Text != T("내일 {0}에 모든 화면을 끕니다", time))
                throw new Exception("A new schedule must name its target and time next to Save: " + editor.SoonNotice.Text);
            if (AutomationProperties.GetHelpText(editor.Save) != editor.SoonNotice.Text)
                throw new Exception("The Save button does not announce the target and time");
            if (!editor.ScreenHint.IsVisible) throw new Exception("No hint about turning the screens on again");
            CheckLanguage(editor, "editor-new");
            Capture(editor, "editor-new");
            Press(editor.EnabledBox);
            if (editor.SoonNotice.IsVisible) throw new Exception("A disabled schedule turns nothing off");
            Press(editor.EnabledBox);
            editor.Kind.SelectedIndex = (int)ActionKind.Shutdown;
            editor.UpdateLayout();
            string locked = T("PC가 잠겨 있거나 로그아웃되어 있으면 건너뜁니다.");
            if (editor.SoonNotice.IsVisible || editor.ScreenHint.IsVisible || !editor.Help.Text.Contains(locked))
                throw new Exception("A warned shutdown must say that a locked PC skips it: " + editor.Help.Text);
            CheckLanguage(editor, "editor-lock");
            editor.Warn.IsChecked = false;
            if (editor.Help.Text.Contains(locked)) throw new Exception("A shutdown without a warning also runs while locked");
        }
        finally { Discard(editor); }
        editor = Open(new State { Paused = true });
        try { if (editor.SoonNotice.IsVisible) throw new Exception("Nothing runs soon while automation is paused"); }
        finally { Discard(editor); }

        var off = new Schedule { Name = korean ? "퇴근 화면 끄기" : "Evening display off", Enabled = true, Time = new(21, 0) };
        var on = off with { Id = Guid.NewGuid(), Name = korean ? "출근 화면 켜기" : "Morning display on", Action = ActionKind.MonitorOn, Time = new(8, 0) };
        var shutdown = off with { Id = Guid.NewGuid(), Name = korean ? "퇴근 종료" : "Evening shutdown", Action = ActionKind.Shutdown, Time = new(22, 0) };
        ImportView[] Import(string name, bool locks, params Schedule[] rules)
        {
            var review = Offscreen(new ImportReview(running, ScheduleChanges.FromJson(Json.Write(new Configuration(1, running.Settings, rules))),
                true, "notes.json", true));
            review.Show();
            try
            {
                review.UpdateLayout();
                CheckLanguage(review, name);
                Capture(review, name);
                if (review.UnattendedNote.IsVisible != locks) throw new Exception("Lock summary is wrong: " + review.UnattendedNote.Text);
                return review.Rows;
            }
            finally { review.Close(); }
        }
        // Import keeps power schedules off, so the note must not depend on the switch.
        var rows = Import("import-notes", true, off, shutdown);
        if (!rows[0].Reason.Contains(T("모든 화면을 다시 켜는 예약 없음")) || !rows[1].Reason.Contains(T("PC가 잠겨 있으면 건너뜀")))
            throw new Exception("Import rows lack their notes: " + string.Join(" | ", rows.Select(r => r.Reason)));
        if (Import("import-paired", false, off, on).Any(r => r.Reason.Contains(T("모든 화면을 다시 켜는 예약 없음"))))
            throw new Exception("The imported display-on schedule was ignored");
        if (!Import("import-on-disabled", false, off, on with { Enabled = false })[0].Reason.Contains(T("다시 켜는 예약이 꺼져 있음")))
            throw new Exception("A disabled display-on schedule must be named");

        // The view of a real PC without approvals. Only the text is built, so nothing is resumed.
        var real = view with { Demo = false, CanEdit = true, DisplayId = "synthetic",
            Data = view.Data with { Paused = true, VerifiedDisplays = [], Rules = [off, shutdown] } };
        string message = MainWindow.ResumeMessage(real, ResumePreview.Of(real, TimeZoneInfo.Local), false);
        if (!message.Contains(T("PC가 잠겨 있으면 건너뛸 예약 {0}건", 2)) || !message.Contains(T("화면을 끈 뒤 다시 켜는 예약이 없습니다 · {0}건", 1)))
            throw new Exception("Resume text lacks the notes: " + message);
        if (!korean && Hangul(message)) throw new Exception("Untranslated resume notes: " + message);
        Console.WriteLine("PASS lock, display-on and new schedule notes in the editor, import and resume text");
    }
    /// <summary>Closes the editor and answers its question about unsaved changes.</summary>
    static void Discard(Editor editor)
    {
        var answer = Dialogs.Answer;
        Dialogs.Answer = _ => true;
        try { editor.Close(); }
        finally { Dialogs.Answer = answer; }
    }
}
