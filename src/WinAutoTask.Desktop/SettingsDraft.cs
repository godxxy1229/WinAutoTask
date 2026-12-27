using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using WinAutoTask.Core;
using WinAutoTask.Windows;
using static WinAutoTask.Core.I18n;
namespace WinAutoTask.Desktop;

/// <summary>
/// Unsaved settings. The page keeps its draft across page changes, refreshes and failed saves. Save is enabled only while a
/// value differs from the last values read from the service. After a save from elsewhere only the fields changed here are
/// compared. A field changed on both sides blocks the save until the latest value is taken, so nothing is overwritten.
/// Closing the window or changing the language with a draft offers save, discard or keep editing.
/// </summary>
public partial class MainWindow
{
    SettingsForm? savedSettings;
    string[] settingsConflicts = [];
    bool loadingSettings, closeChecked;
    internal enum DraftChoice { Keep, Save, Discard }

    /// <summary>The values currently on the page.</summary>
    internal SettingsForm DraftSettings => new(
        int.TryParse(Delay.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) ? seconds : null,
        DoubleClick.IsChecked == true, EarlyNotice.IsChecked == true, IgnoreKana.IsChecked == true, RecoverMonitor.IsChecked == true);
    /// <summary>True when a value on the page differs from the last values read from the service.</summary>
    internal bool SettingsDirty => savedSettings != null && DraftSettings != savedSettings;
    internal string[] SettingsConflicts => settingsConflicts;

    static string FieldName(string key) => key switch
    {
        nameof(SettingsForm.StartWait) => T("서비스 시작 후 대기"),
        nameof(SettingsForm.DoubleClick) => T("트레이 아이콘 더블클릭"),
        nameof(SettingsForm.EarlyNotice) => T("종료·재시작 10분 전 알림"),
        nameof(SettingsForm.IgnoreKana) => T("단축키에서 한영 키 제외"),
        _ => T("모니터 상태 복구")
    };
    static string FieldNames(IEnumerable<string> keys) => string.Join(", ", keys.Select(FieldName));

    /// <summary>Writes values to the page. A start delay the user typed is kept when it already means the same number.</summary>
    void ShowSettingsForm(SettingsForm form)
    {
        loadingSettings = true;
        try
        {
            if (form.StartWait is { } wait && DraftSettings.StartWait != wait) Delay.Text = wait.ToString(CultureInfo.InvariantCulture);
            DoubleClick.IsChecked = form.DoubleClick; EarlyNotice.IsChecked = form.EarlyNotice;
            IgnoreKana.IsChecked = form.IgnoreKana; RecoverMonitor.IsChecked = form.RecoverMonitor;
        }
        finally { loadingSettings = false; }
    }
    void AcceptSettings(Snapshot s, SettingsForm shown)
    {
        ShowSettingsForm(shown);
        savedSettings = SettingsForm.Of(s.Data);
        configVersion = s.Data.Version;
        settingsConflicts = [];
    }
    /// <summary>Runs on every successful read. A clean page follows the service. A draft is merged or marked as a conflict.</summary>
    void SyncSettings(Snapshot s)
    {
        var latest = SettingsForm.Of(s.Data);
        if (!SettingsDirty) AcceptSettings(s, latest);
        // A restored service can return different values under the same version.
        else if (configVersion != s.Data.Version || latest != savedSettings || settingsConflicts.Length != 0)
        {
            var (merged, conflicts) = SettingsForm.Rebase(savedSettings!, DraftSettings, latest);
            if (conflicts.Length == 0) AcceptSettings(s, merged);
            else settingsConflicts = conflicts;
        }
        ShowDraftState();
    }
    void SettingsEdited(object sender, RoutedEventArgs e) { if (!loadingSettings) ShowDraftState(); }
    void DelayEdited(object sender, TextChangedEventArgs e) => SettingsEdited(sender, e);
    /// <summary>Save state, field marks, the note under the form and the navigation mark.</summary>
    void ShowDraftState()
    {
        if (savedSettings == null) { SavePrefs.IsEnabled = false; return; }
        var changed = DraftSettings.Changes(savedSettings);
        bool dirty = changed.Length > 0, conflict = dirty && settingsConflicts.Length > 0;
        SavePrefs.IsEnabled = dirty && !conflict && CanEdit;
        // Discarding offline only restores our last saved copy. Never interrupt a save in progress.
        DiscardPrefs.IsEnabled = CanEdit || !connected && !working && !stopping;
        DiscardPrefs.Visibility = VisibleIf(dirty);
        TakeLatest.Visibility = VisibleIf(conflict);
        string note = conflict ? T("다른 곳에서 먼저 저장한 값과 겹칩니다 · {0}", FieldNames(settingsConflicts)) + "\n" +
                T("덮어쓰지 않도록 저장을 막았습니다. 최신 값을 불러온 뒤 다시 변경하세요.") :
            dirty ? T("저장하지 않은 변경 {0}건 · {1}", changed.Length, FieldNames(changed)) : "";
        DraftNote.Visibility = VisibleIf(note.Length > 0);
        DraftNote.SetResourceReference(TextBlock.ForegroundProperty, conflict ? "Alert" : "Blue");
        if (DraftNote.Text != note)
        {
            DraftNote.Text = note;
            if (note.Length > 0 && UIElementAutomationPeer.FromElement(DraftNote) is { } peer) peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
        (string Key, Control Field)[] fields = [(nameof(SettingsForm.StartWait), Delay), (nameof(SettingsForm.DoubleClick), DoubleClick),
            (nameof(SettingsForm.EarlyNotice), EarlyNotice), (nameof(SettingsForm.IgnoreKana), IgnoreKana), (nameof(SettingsForm.RecoverMonitor), RecoverMonitor)];
        foreach (var (key, field) in fields) field.FontWeight = changed.Contains(key) ? FontWeights.SemiBold : FontWeights.Normal;
        MarkSettingsNav();
    }
    /// <summary>The settings entry in the rail reports an unsaved draft, also to screen readers.</summary>
    void MarkSettingsNav()
    {
        var nav = (RadioButton)NavBar.Children[3];
        string label = nav.ToolTip.ToString()!;
        bool dirty = SettingsDirty;
        nav.Content = RailStatus.Visibility != Visibility.Visible ? "" : dirty ? label + "  •" : label;
        AutomationProperties.SetName(nav, dirty ? T("{0} · 저장하지 않은 변경 있음", label) : label);
    }
    async void SaveSettings(object sender, RoutedEventArgs e)
    {
        if (await SaveDraft()) Info(T("설정을 저장했습니다."));
    }
    /// <summary>Reads the service first so a save from elsewhere is merged or blocked here, then saves with that version.</summary>
    async Task<bool> SaveDraft()
    {
        if (!CanEdit || savedSettings == null) return false;
        if (DraftSettings.StartWait == null) { Info(T("시작 대기는 초 단위 정수를 입력하세요.")); return false; }
        await Refresh(true);
        if (settingsConflicts.Length > 0 && SettingsDirty)
        {
            Info(T("다른 곳에서 먼저 저장한 설정과 겹칩니다. 최신 값을 불러온 뒤 다시 저장하세요."));
            return false;
        }
        if (!SettingsDirty) return true;
        if (model == null || !CanEdit) return false;
        var draft = DraftSettings;
        return await Change(new(Operation.Settings) { Version = configVersion, RecoverMonitor = draft.RecoverMonitor,
            Settings = draft.ToPreferences(model.Data.Settings) }) && !SettingsDirty;
    }
    void DiscardSettings(object sender, RoutedEventArgs e)
    {
        if (HasData && model != null) { savedSettings = null; AcceptSettings(model, SettingsForm.Of(model.Data)); }
        else if (savedSettings != null) { ShowSettingsForm(savedSettings); settingsConflicts = []; }
        ShowDraftState();
    }
    /// <summary>Takes the latest values for the conflicting fields and keeps the other changes in the draft.</summary>
    void TakeLatestSettings(object sender, RoutedEventArgs e)
    {
        if (!HasData || model == null || savedSettings == null) return;
        var latest = SettingsForm.Of(model.Data);
        var (merged, conflicts) = SettingsForm.Rebase(savedSettings, DraftSettings, latest);
        AcceptSettings(model, merged.Take(latest, conflicts));
        ShowDraftState();
        Delay.Focus();
    }
    /// <summary>Save, discard or keep editing. Cancel keeps editing and has focus first.</summary>
    DraftChoice AskDraft()
    {
        string title = T("저장하지 않은 설정");
        string text = T("저장하지 않은 변경 {0}건 · {1}", DraftSettings.Changes(savedSettings!).Length, FieldNames(DraftSettings.Changes(savedSettings!))) +
            "\n" + T("저장하지 않으면 이 변경은 사라집니다.");
        if (Dialogs.Answer is { } answer) return answer(title + "\n" + text) ? DraftChoice.Save : DraftChoice.Keep;
        var dialog = Dialogs.Create(this, title, text, T("저장"), T("계속 편집"), DialogTone.Question);
        dialog.PrimaryButton.IsEnabled = CanEdit;
        bool discard = false;
        var drop = new Button
        {
            Content = new TextBlock { Text = T("저장 안 함"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
            MinWidth = 104, MinHeight = 36, Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(8, 4, 0, 4),
            BorderThickness = new Thickness(1), Template = (ControlTemplate)dialog.FindResource("DialogButton"),
            Cursor = System.Windows.Input.Cursors.Hand, FocusVisualStyle = null
        };
        AutomationProperties.SetName(drop, T("저장 안 함"));
        drop.SetResourceReference(BackgroundProperty, "Card");
        drop.SetResourceReference(BorderBrushProperty, "Line");
        drop.SetResourceReference(ForegroundProperty, "Ink");
        drop.Click += (_, _) => { discard = true; if (dialog.IsVisible) dialog.Close(); };
        ((Panel)dialog.PrimaryButton.Parent).Children.Insert(1, drop);
        if (dialog.Ask()) return DraftChoice.Save;
        return discard ? DraftChoice.Discard : DraftChoice.Keep;
    }
    /// <summary>True when the window may leave the page: no draft, a saved draft or a discarded draft.</summary>
    internal async Task<bool> LeaveSettings()
    {
        if (!SettingsDirty) return true;
        if (TopDialog() is { } visible) { visible.Activate(); return false; }
        switch (AskDraft())
        {
            case DraftChoice.Discard: DiscardSettings(this, new()); return true;
            case DraftChoice.Save: if (await SaveDraft()) return true; break;
        }
        SelectPage(3);
        return false;
    }
    void ClosingWithDraft(object? sender, CancelEventArgs e)
    {
        if (reopening || !ready || Dispatcher.HasShutdownStarted) return;
        // A pause the user asked for comes first, also after the draft question was already answered.
        if (HoldsPause()) { e.Cancel = true; closeChecked = false; return; }
        // The editor has closed, but its input is not stored yet. Closing now would lose it when the save fails.
        if (editing)
        {
            e.Cancel = true; closeChecked = false;
            ShowNote(T("예약을 저장하고 있습니다. 끝난 뒤 창을 닫으세요."));
            return;
        }
        if (closeChecked || !SettingsDirty) return;
        e.Cancel = true;
        Dispatcher.InvokeAsync(async () =>
        {
            if (!await LeaveSettings()) return;
            closeChecked = true;
            Close();
        });
    }
}
