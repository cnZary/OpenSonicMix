using System.Windows;
using System.Windows.Input;
using SonicCube.Panel.Ipc;
using SonicCube.Panel.Localization;
using SonicCube.Panel.Startup;
using SonicCube.Shared.Ipc;

namespace SonicCube.Panel.Views;

/// <summary>
/// 设置窗口。工作模式切换立即通知 Tray;低占用模式下重连复选框置灰但保留配置值;
/// 48V 自动开启需安全授权(持久化);语言切换无需重启。
/// client 为空时仅在内存中预览设置,通过 SettingsSaved 回传。
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly TrayClient? _client;
    private SettingsDto _settings;
    private bool _loading;
    private bool _phantomConsentGrantedThisSession;
    private bool _saving;
    private SettingsDto? _retrySettings;
    private SettingsDto? _deferredUpdate;
    private bool _confirmingPhantom;
    internal Func<SettingsDto, Task<IpcMessage?>>? SaveSettings { get; set; }

    /// <summary>The part of the screen this window may use. Tests replace it with other screen sizes.</summary>
    internal Func<Rect?> ScreenArea { get; set; }

    public event Action<SettingsDto>? SettingsSaved;

    public SettingsWindow(TrayClient? client, SettingsDto current)
    {
        _client = client;
        SaveSettings = client is null ? null : dto => client.UpdateSettingsAsync(dto);
        ScreenArea = () => ScreenFit.WorkArea(this);
        _settings = current;
        InitializeComponent();
        OpenLog.IsEnabled = _client is not null;
        System.Windows.Controls.ToolTipService.SetShowOnDisabled(OpenLog, _client is null);
        Lang.Items.Add(Loc.Get("LanguageAuto"));
        Lang.Items.Add("English");
        Lang.Items.Add("简体中文");
        foreach (var source in TrayIconSource.All) TrayIcon.Items.Add(TextFor(source));
        LoadFrom(current);
        ApplyLocalization();
        Loc.LanguageChanged += ApplyLocalization;
        Closed += (_, _) => Loc.LanguageChanged -= ApplyLocalization;
        WireEvents();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        KeepOnScreen();
        // The height follows the content, for example when an error message takes several lines.
        SizeChanged += (_, _) => KeepOnScreen();
    }

    private void KeepOnScreen()
    {
        if (ScreenArea() is not { } area) return;
        MaxHeight = area.Height;
        // SizeChanged comes before Windows resizes the window, so ask the layout for the height and not Windows.
        Top = Math.Max(area.Top, Math.Min(Top, area.Bottom - ActualHeight));
    }

    private void WireEvents()
    {
        Lang.SelectionChanged += async (_, _) => await OnLanguageChangedAsync();
        TrayIcon.SelectionChanged += async (_, _) => await SaveAsync();
        foreach (var box in new[] { Lang, TrayIcon })
            box.PreviewMouseWheel += (_, e) =>
            {
                if (box.IsDropDownOpen) return;
                // The closed box would pick another entry, and the settings would not scroll.
                e.Handled = true;
                FieldsScroll.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent });
            };
        StartWithWindows.Checked += async (_, _) => await SaveAsync();
        StartWithWindows.Unchecked += async (_, _) => await SaveAsync();
        ModeLow.Checked += async (_, _) => await OnModeChangedAsync();
        ModeFast.Checked += async (_, _) => await OnModeChangedAsync();
        Enable48V.Checked += async (_, _) => await OnEnable48VChangedAsync();
        Enable48V.Unchecked += async (_, _) => await OnEnable48VChangedAsync();
        EnableEFX.Checked += async (_, _) => await SaveAsync();
        EnableEFX.Unchecked += async (_, _) => await SaveAsync();
        Reapply.Checked += async (_, _) => await SaveAsync();
        Reapply.Unchecked += async (_, _) => await SaveAsync();
        AlwaysOnTop.Checked += async (_, _) => await SaveAsync();
        AlwaysOnTop.Unchecked += async (_, _) => await SaveAsync();
        OpenLog.Click += (_, _) => OpenLogDir();
        CloseBtn.Click += (_, _) => Close();
        RetryBtn.Click += async (_, _) =>
        {
            if (_retrySettings is { } retry) await PersistAsync(retry);
        };
    }

    private void LoadFrom(SettingsDto s)
    {
        _loading = true;
        Lang.SelectedIndex = s.Language switch { "en-US" => 1, "zh-CN" => 2, _ => 0 };
        TrayIcon.SelectedIndex = TrayIconSource.All.ToList().IndexOf(TrayIconSource.Find(s.TrayIcon) ?? TrayIconSource.Default);
        StartWithWindows.IsChecked = s.StartWithWindows ?? false;
        bool fast = string.Equals(s.WorkMode ?? "fastConnection", "fastConnection", StringComparison.OrdinalIgnoreCase);
        ModeFast.IsChecked = fast;
        ModeLow.IsChecked = !fast;
        Enable48V.IsChecked = s.Enable48V ?? false;
        EnableEFX.IsChecked = s.EnableEFX ?? false;
        Reapply.IsChecked = s.ReapplyOnReconnect ?? true;
        AlwaysOnTop.IsChecked = s.AlwaysOnTop ?? false;
        UpdateReapplyEnabled(fast);
        _loading = false;
    }

    /// <summary>
    /// Shows a change made outside this window, such as a work mode picked in the tray menu.
    /// Every save sends all fields, so outdated controls would undo that change.
    /// </summary>
    internal void ApplyExternalSettings(SettingsDto settings)
    {
        // A running save or an open 48V prompt still needs the controls as they are; apply this afterwards.
        if (_saving || _confirmingPhantom) { _deferredUpdate = settings; return; }
        _settings = settings;
        LoadFrom(settings);
        if (_retrySettings is null) return;
        // The failed save was built from values that are now outdated, so it must not be resent.
        _retrySettings = null;
        RetryBtn.Visibility = Visibility.Collapsed;
        SaveStatus.Text = "";
    }

    private SettingsDto? TakeDeferredUpdate()
    {
        var update = _deferredUpdate;
        _deferredUpdate = null;
        return update;
    }

    private void UpdateReapplyEnabled(bool fast)
    {
        // 低占用模式:置灰不可改,但保留勾选值(不清空 Reapply.IsChecked)。
        Reapply.IsEnabled = fast;
        ReapplyHint.Visibility = fast ? Visibility.Collapsed : Visibility.Visible;
    }

    private bool IsFast => ModeFast.IsChecked == true;

    private async Task OnModeChangedAsync()
    {
        if (_loading) return;
        UpdateReapplyEnabled(IsFast);
        await SaveAsync();
    }

    private async Task OnEnable48VChangedAsync()
    {
        if (_loading) return;
        if (_client is not null && Enable48V.IsChecked == true && !(_settings.PhantomPowerConsent ?? false) && !_phantomConsentGrantedThisSession)
        {
            bool accepted;
            _confirmingPhantom = true;
            try { accepted = ShowPhantomConsent(); }
            finally { _confirmingPhantom = false; }
            if (TakeDeferredUpdate() is { } update) ApplyExternalSettings(update);
            // The update may have reloaded the checkbox, so set it from the user's answer.
            _loading = true;
            Enable48V.IsChecked = accepted;
            _loading = false;
            if (!accepted) return;
            _phantomConsentGrantedThisSession = true;
        }
        await SaveAsync();
    }

    private bool ShowPhantomConsent()
    {
        var dlg = new Window
        {
            Title = Loc.Get("PhantomWarningTitle"),
            Width = 460, SizeToContent = SizeToContent.Height,
            Owner = this,
            Background = (System.Windows.Media.Brush)FindResource("BrushWindow"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
        };
        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(16) };
        var msg = new System.Windows.Controls.TextBlock
        {
            Text = Loc.Get("PhantomWarning"),
            Foreground = (System.Windows.Media.Brush)FindResource("BrushText"),
            TextWrapping = TextWrapping.Wrap,
        };
        var consent = new System.Windows.Controls.CheckBox
        {
            Content = Loc.Get("PhantomConsent"),
            Foreground = (System.Windows.Media.Brush)FindResource("BrushText"),
            Style = (Style)FindResource("PlainCheck"),
            Margin = new Thickness(0, 12, 0, 14),
        };
        var row = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new System.Windows.Controls.Button { Content = "OK", Width = 90, Margin = new Thickness(0, 0, 8, 0), IsEnabled = false, Style = (Style)FindResource("PrimaryButton") };
        var cancel = new System.Windows.Controls.Button { Content = Loc.Get("Cancel"), Width = 90, Style = (Style)FindResource("SubtleButton") };
        consent.Checked += (_, _) => ok.IsEnabled = true;
        consent.Unchecked += (_, _) => ok.IsEnabled = false;
        ok.Click += (_, _) => { dlg.DialogResult = true; dlg.Close(); };
        cancel.Click += (_, _) => { dlg.DialogResult = false; dlg.Close(); };
        row.Children.Add(ok); row.Children.Add(cancel);
        panel.Children.Add(msg); panel.Children.Add(consent); panel.Children.Add(row);
        dlg.Content = panel;
        return dlg.ShowDialog() == true && consent.IsChecked == true;
    }

    private async Task OnLanguageChangedAsync()
    {
        if (_loading) return;
        string lang = Lang.SelectedIndex switch { 1 => "en-US", 2 => "zh-CN", _ => "auto" };
        _loading = true;
        try { Loc.Apply(lang); }
        finally { _loading = false; }
        await SaveAsync();
    }

    private async Task SaveAsync()
    {
        if (_loading || _saving) return;
        var dto = new SettingsDto
        {
            Language = Lang.SelectedIndex switch { 1 => "en-US", 2 => "zh-CN", _ => "auto" },
            StartWithWindows = StartWithWindows.IsChecked,
            WorkMode = IsFast ? "fastConnection" : "lowResource",
            Enable48V = Enable48V.IsChecked,
            EnableEFX = EnableEFX.IsChecked,
            ReapplyOnReconnect = Reapply.IsChecked,
            AlwaysOnTop = AlwaysOnTop.IsChecked,
            TrayIcon = TrayIconSource.All[TrayIcon.SelectedIndex].Name,
            PhantomPowerConsent = _client is null || Enable48V.IsChecked != true
                ? false
                : (_phantomConsentGrantedThisSession || (_settings.PhantomPowerConsent ?? false)),
        };
        await PersistAsync(dto);
    }

    private async Task PersistAsync(SettingsDto dto)
    {
        if (_saving) return;
        if (SaveSettings is null)
        {
            _settings = dto;
            SettingsSaved?.Invoke(dto);
            return;
        }
        _saving = true;
        SettingsFields.IsEnabled = CloseBtn.IsEnabled = false;
        RetryBtn.Visibility = Visibility.Collapsed;
        SaveStatus.Text = Loc.Get("SettingsSaving");
        try
        {
            IpcMessage? resp;
            try { resp = await SaveSettings(dto); }
            catch { resp = null; }
            if (resp?.Success == true)
            {
                // A broadcast received during the save is at least as new as the values that were sent.
                var current = TakeDeferredUpdate() ?? dto;
                _settings = current;
                _retrySettings = null;
                LoadFrom(current);
                ApplySavedLanguage(current);
                SettingsSaved?.Invoke(current);
                SaveStatus.Text = Loc.Get("SettingsSaved");
            }
            else
            {
                var update = TakeDeferredUpdate();
                _settings = update ?? _settings;
                // Resending would undo a change made elsewhere in the meantime, so offer it only without one.
                _retrySettings = update is null ? dto : null;
                LoadFrom(_settings);
                ApplySavedLanguage(_settings);
                string key = "Err_" + (resp?.ErrorCode ?? "disconnected");
                string detail = Loc.Get(key);
                if (detail == key) detail = Loc.Get("Err_error");
                SaveStatus.Text = Loc.Format("SettingsSaveFailed", detail);
                RetryBtn.Visibility = _retrySettings is null ? Visibility.Collapsed : Visibility.Visible;
            }
        }
        finally
        {
            _saving = false;
            SettingsFields.IsEnabled = CloseBtn.IsEnabled = true;
        }
    }

    private void ApplySavedLanguage(SettingsDto dto)
    {
        _loading = true;
        try { Loc.Apply(dto.Language ?? "auto"); }
        finally { _loading = false; }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_saving) e.Cancel = true;
        base.OnClosing(e);
    }

    private void OpenLogDir()
    {
        if (_client is null) return;
        try
        {
            var dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SonicCubePanel", "logs");
            System.IO.Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch { }
    }

    private void ApplyLocalization()
    {
        Title = Loc.Get("Settings");
        GGeneral.Header = Loc.Get("General");
        GConn.Header = Loc.Get("Connection");
        GStartup.Header = Loc.Get("StartupBehavior");
        GReconnect.Header = Loc.Get("DeviceReconnect");
        GOther.Header = Loc.Get("Other");
        LLanguage.Text = Loc.Get("Language");
        LTrayIcon.Text = Loc.Get("TrayIcon");
        LMidiWorkMode.Text = Loc.Get("MidiWorkMode");
        LLogDir.Text = Loc.Get("LogDir");
        StartWithWindows.Content = Loc.Get("StartWithWindows");
        ModeLow.Content = Loc.Get("ModeLowResource");
        ModeFast.Content = Loc.Get("ModeFastConnection");
        Enable48V.Content = Loc.Get("AutoEnable48V");
        EnableEFX.Content = Loc.Get("AutoEnableEFX");
        Reapply.Content = Loc.Get("ReapplyOnReconnect");
        ReapplyHint.Text = Loc.Get("OnlyFastMode");
        AlwaysOnTop.Content = Loc.Get("AlwaysOnTop");
        OpenLog.Content = Loc.Get("Open");
        RetryBtn.Content = Loc.Get("Retry");
        OpenLog.ToolTip = _client is null ? Loc.Get("Simulated") : null;
        ReplaceItems(Lang, [Loc.Get("LanguageAuto")]);
        ReplaceItems(TrayIcon, [.. TrayIconSource.All.Select(TextFor)]);
    }

    private static string TextFor(TrayIconSource source)
    {
        if (source == TrayIconSource.Fixed) return Loc.Get("TrayIconFixed");
        string channel = Loc.Get(source.Channel switch { 0 => "ChMic1", 1 => "ChLineInst2", 2 => "ChUsbPlayback", _ => "ChOtgPlayback" });
        return $"{channel} - {Loc.Get(source.IsSend ? "Send" : "Volume")}";
    }

    /// <summary>
    /// Replaces the first entries. Doing that to the selected one clears the ComboBox selection, so restore it
    /// without triggering a save.
    /// </summary>
    private void ReplaceItems(System.Windows.Controls.ComboBox box, string[] texts)
    {
        int selected = box.SelectedIndex;
        bool wasLoading = _loading;
        _loading = true;
        try
        {
            for (int i = 0; i < texts.Length; i++) box.Items[i] = texts[i];
            box.SelectedIndex = selected;
        }
        finally { _loading = wasLoading; }
    }
}
