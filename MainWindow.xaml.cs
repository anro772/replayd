using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Replayd.Services;
using Forms = System.Windows.Forms;

namespace Replayd;

public partial class MainWindow : Window
{
    private const string MicDefault = "__default__";
    private const string MicOff = "__off__";

    private readonly SettingsService _settings;
    private ICaptureEngine _buffer;
    private readonly Action _saveClip;
    private readonly HotkeyService _hotkey;
    private readonly Action _rebuildEngine;
    private readonly HotkeyService _fpsHotkey;
    private readonly Action _toggleFpsOverlay;

    private bool _loading = true;
    /// <summary>Which binding the next keypress rebinds: "save", "fps", or null when not capturing.</summary>
    private string? _capturingHotkey;
    private bool _wasRunning;
    private DateTime? _armedSince;
    private readonly DispatcherTimer _restartDebounce;
    private readonly DispatcherTimer _fillTimer;

    private Storyboard? _pulseStory;

    public MainWindow(SettingsService settings, ICaptureEngine buffer, Action saveClip, HotkeyService hotkey,
                      Action rebuildEngine, HotkeyService fpsHotkey, Action toggleFpsOverlay)
    {
        _settings = settings;
        _buffer = buffer;
        _saveClip = saveClip;
        _hotkey = hotkey;
        _rebuildEngine = rebuildEngine;
        _fpsHotkey = fpsHotkey;
        _toggleFpsOverlay = toggleFpsOverlay;
        InitializeComponent();

        _restartDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _restartDebounce.Tick += (_, _) =>
        {
            _restartDebounce.Stop();
            if (_buffer.IsRunning) { _buffer.Stop(); _buffer.Start(); }
        };

        _fillTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _fillTimer.Tick += (_, _) => UpdateGauge();

        PreviewKeyDown += OnPreviewKeyDown;
        RestoreWindowBounds();
        PopulateControls();
        LoadSettingsIntoUi();
        _loading = false;
        // Reflect once now, and again after the template is applied so the ArmButton's
        // templated parts (dot/label/border) pick up the current state.
        ReflectBufferState();
        Loaded += (_, _) => ReflectBufferState();
        // Stop rendering the gauge/animation when hidden to the tray (saves GPU while gaming).
        IsVisibleChanged += (_, _) => UpdateLiveVisuals();
    }

    // ---------------- population / load ----------------

    private void PopulateControls()
    {
        ResolutionCombo.Items.Add(new ComboBoxItem { Content = "Native (full monitor)", Tag = "native" });
        ResolutionCombo.Items.Add(new ComboBoxItem { Content = "1080p", Tag = "1080p" });
        ResolutionCombo.Items.Add(new ComboBoxItem { Content = "720p", Tag = "720p" });

        foreach (var fps in new[] { 30, 60 })
            FpsCombo.Items.Add(new ComboBoxItem { Content = $"{fps} fps", Tag = fps });

        var screens = Forms.Screen.AllScreens;
        for (int i = 0; i < screens.Length; i++)
        {
            var b = screens[i].Bounds;
            var primary = screens[i].Primary ? "  (primary)" : "";
            MonitorCombo.Items.Add(new ComboBoxItem { Content = $"Monitor {i} — {b.Width}×{b.Height}{primary}", Tag = i });
        }
        if (screens.Length == 0)
            MonitorCombo.Items.Add(new ComboBoxItem { Content = "Monitor 0", Tag = 0 });

        MicCombo.Items.Add(new ComboBoxItem { Content = "System default mic", Tag = MicDefault });
        foreach (var m in AudioDevices.Microphones())
            MicCombo.Items.Add(new ComboBoxItem { Content = m.Name, Tag = m.Id });
        MicCombo.Items.Add(new ComboBoxItem { Content = "No microphone", Tag = MicOff });

        foreach (var e in EncoderProfile.AvailableEncoders())
            EncoderCombo.Items.Add(new ComboBoxItem { Content = e.Label, Tag = e.Value });

        CaptureEngineCombo.Items.Add(new ComboBoxItem { Content = "Desktop Duplication", Tag = "ffmpeg" });
        CaptureEngineCombo.Items.Add(new ComboBoxItem { Content = "Native · WGC (beta)", Tag = "native" });
    }

    /// <summary>Called by App after it swaps the capture engine.</summary>
    public void SetEngine(ICaptureEngine engine) => _buffer = engine;

    private void UpdateEncoderBadge() =>
        EncoderBadge.Text = EncoderProfile.For(_settings.Settings).Description;

    private void UpdateVideoHint()
    {
        bool native = _settings.Settings.Resolution == "native";
        VideoHint.Text = native
            ? "Native is lightest for gaming — capture + encode stay fully on the GPU, nothing on the CPU. Size follows bitrate, not resolution."
            : "Scaled modes downscale on the CPU (some CPU + memory-copy cost). For maximum in-game FPS, use Native.";
    }

    private void LoadSettingsIntoUi()
    {
        var s = _settings.Settings;

        SelectByTag(ResolutionCombo, s.Resolution);
        SelectByTag(FpsCombo, s.Fps);
        SelectByTag(MonitorCombo, s.MonitorIndex);
        SelectByTag(MicCombo, s.MicDeviceId ?? MicDefault, isMic: true);
        SelectByTag(EncoderCombo, s.Encoder);
        SelectByTag(CaptureEngineCombo, s.CaptureEngine);
        UpdateEncoderBadge();

        BufferLenSlider.Value = s.BufferSeconds;
        BitrateSlider.Value = s.BitrateMbps;
        DesktopVolSlider.Value = s.DesktopGain * 100;
        MicVolSlider.Value = s.MicGain * 100;

        OutputBox.Text = _settings.ResolvedOutputDir;
        StartupToggle.IsChecked = StartupService.IsEnabled();
        ArmOnLaunchToggle.IsChecked = s.StartBufferOnLaunch;

        HotkeyText.Text = HotkeyService.Format(s.HotkeyMods, s.HotkeyVk);
        FpsHotkeyText.Text = HotkeyService.Format(s.FpsHotkeyMods, s.FpsHotkeyVk);
        FpsOverlayToggle.IsChecked = s.FpsOverlayEnabled;
        UpdateReadouts();
        UpdateVideoHint();
    }

    private void UpdateReadouts()
    {
        var s = _settings.Settings;
        BufferLenValue.Text = $"{s.BufferSeconds} s";
        HoldingText.Text = FormatClock(s.BufferSeconds);
        HoldingUnit.Text = s.BufferSeconds >= 60 ? "min:sec" : "seconds";
        BitrateValue.Text = $"{s.BitrateMbps} Mbps";
        DesktopVolValue.Text = $"{(int)Math.Round(s.DesktopGain * 100)}%";
        MicVolValue.Text = $"{(int)Math.Round(s.MicGain * 100)}%";
        StripStartLabel.Text = "−" + FormatMs(s.BufferSeconds);
        UpdateGauge();
    }

    private static string FormatClock(int seconds) =>
        seconds >= 60 ? $"{seconds / 60}:{seconds % 60:D2}" : seconds.ToString();

    // ---------------- capture settings ----------------

    private void Capture_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        var s = _settings.Settings;
        s.Resolution = (string)((ComboBoxItem)ResolutionCombo.SelectedItem).Tag;
        s.Fps = (int)((ComboBoxItem)FpsCombo.SelectedItem).Tag;
        s.MonitorIndex = (int)((ComboBoxItem)MonitorCombo.SelectedItem).Tag;
        var micTag = (string)((ComboBoxItem)MicCombo.SelectedItem).Tag;
        s.MicDeviceId = micTag switch { MicDefault => null, MicOff => "", _ => micTag };
        UpdateVideoHint();
        ApplyCaptureChange();
    }

    private void Encoder_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _settings.Settings.Encoder = (string)((ComboBoxItem)EncoderCombo.SelectedItem).Tag;
        UpdateEncoderBadge();
        ApplyCaptureChange();
    }

    private void Engine_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _settings.Settings.CaptureEngine = (string)((ComboBoxItem)CaptureEngineCombo.SelectedItem).Tag;
        _settings.Save();
        _rebuildEngine();   // swap ffmpeg ↔ native and restart if it was armed
    }

    private void BufferLen_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        _settings.Settings.BufferSeconds = (int)Math.Round(e.NewValue);
        UpdateReadouts();
        ApplyCaptureChange();
    }

    private void BufferPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && int.TryParse((string)b.Tag, out int v))
            BufferLenSlider.Value = v; // triggers BufferLen_Changed
    }

    private void Bitrate_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        _settings.Settings.BitrateMbps = (int)Math.Round(e.NewValue);
        UpdateReadouts();
        ApplyCaptureChange();
    }

    private void DesktopVol_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        _settings.Settings.DesktopGain = e.NewValue / 100.0;
        UpdateReadouts();
        ApplyCaptureChange();
    }

    private void MicVol_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        _settings.Settings.MicGain = e.NewValue / 100.0;
        UpdateReadouts();
        ApplyCaptureChange();
    }

    /// <summary>Persist and, if the buffer is live, restart it (debounced) so the change takes effect.</summary>
    private void ApplyCaptureChange()
    {
        _settings.Save();
        if (_buffer.IsRunning)
        {
            _restartDebounce.Stop();
            _restartDebounce.Start();
            StripCaption.Text = "Applying settings…";
        }
    }

    // ---------------- buffer / arm ----------------

    private void Arm_Click(object sender, RoutedEventArgs e)
    {
        if (_buffer.IsRunning) _buffer.Stop();
        else _buffer.Start();
        ReflectBufferState();
    }

    public void ReflectBufferState()
    {
        bool on = _buffer.IsRunning;
        var accent = (Brush)FindResource("AccentBrush");
        var live = (Brush)FindResource("LiveBrush");
        var muted = (Brush)FindResource("MutedBrush");
        var dim = (Brush)FindResource("TextDimBrush");

        StatePillText.Text = on ? "LIVE" : "STANDBY";
        StatePillText.Foreground = on ? live : dim;
        StateDot.Fill = on ? live : muted;

        var recDot = (System.Windows.Shapes.Ellipse)ArmButton.Template.FindName("RecDot", ArmButton);
        var armLabel = (TextBlock)ArmButton.Template.FindName("ArmLabel", ArmButton);
        var ab = (Border)ArmButton.Template.FindName("ab", ArmButton);
        if (recDot is not null) recDot.Fill = on ? live : muted;
        if (armLabel is not null) armLabel.Text = on ? "ARMED" : "ARM";
        if (ab is not null) ab.BorderBrush = on ? accent : (Brush)FindResource("BorderHiBrush");

        StripRecDot.Opacity = on ? 1 : 0;
        StripEdgeText.Foreground = on ? accent : muted;

        // Track the arming moment so the gauge can show the buffer filling up.
        if (on && !_wasRunning) _armedSince = DateTime.UtcNow;
        if (!on) _armedSince = null;
        _wasRunning = on;

        UpdateLiveVisuals();
    }

    /// <summary>Run the gauge/pulse only when armed AND visible — a hidden window shouldn't render.</summary>
    private void UpdateLiveVisuals()
    {
        if (_buffer.IsRunning && IsVisible)
        {
            StartArmedAnimation();
            _fillTimer.Start();
        }
        else
        {
            StopArmedAnimation();
            _fillTimer.Stop();
        }
        UpdateGauge();
    }

    /// <summary>Drives the buffer gauge: fill width = how much footage is currently held.</summary>
    private void UpdateGauge()
    {
        int total = Math.Max(1, _settings.Settings.BufferSeconds);
        if (_armedSince is null || !_buffer.IsRunning)
        {
            BufferFill.Opacity = 0;
            BufferFill.Width = 0;
            StripCaption.Text = "Buffer is off. Arm it to start holding the last few seconds.";
            return;
        }

        double held = Math.Min((DateTime.UtcNow - _armedSince.Value).TotalSeconds, total);
        double w = BufferStripGrid.ActualWidth;
        BufferFill.Opacity = 1;
        BufferFill.Width = Math.Max(0, w * (held / total));

        StripCaption.Text = held >= total - 0.5
            ? $"Holding the full {FormatMs(total)}. Press {HotkeyText.Text} to save it."
            : $"Filling… holding {FormatMs((int)held)} of {FormatMs(total)}.";
    }

    private static string FormatMs(int seconds) => $"{seconds / 60}:{seconds % 60:D2}";

    private void StartArmedAnimation()
    {
        StopArmedAnimation();
        var pulse = new DoubleAnimation(1, 0.3, TimeSpan.FromSeconds(0.85))
        { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
        _pulseStory = new Storyboard();
        _pulseStory.Children.Add(pulse);
        Storyboard.SetTarget(pulse, StripRecDot);
        Storyboard.SetTargetProperty(pulse, new PropertyPath(OpacityProperty));
        _pulseStory.Begin();
    }

    private void StopArmedAnimation()
    {
        _pulseStory?.Stop();
        _pulseStory = null;
    }

    /// <summary>Quick amber flash across the gauge when a clip is grabbed.</summary>
    public void PulseCapture()
    {
        var flash = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        flash.KeyFrames.Add(new LinearDoubleKeyFrame(0.55, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        flash.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(450))));
        CaptureFlash.BeginAnimation(OpacityProperty, flash);
    }

    // ---------------- hotkey rebind ----------------

    private void Hotkey_Click(object sender, RoutedEventArgs e) => BeginHotkeyCapture("save");

    private void FpsHotkey_Click(object sender, RoutedEventArgs e) => BeginHotkeyCapture("fps");

    private void BeginHotkeyCapture(string which)
    {
        _capturingHotkey = which;
        if (which == "save") { HotkeyText.Text = "press keys…"; HotkeyHint.Text = "Esc to cancel"; }
        else { FpsHotkeyText.Text = "press keys…"; FpsHotkeyHint.Text = "Esc to cancel"; }
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_capturingHotkey is null) return;
        e.Handled = true;

        if (e.Key == Key.Escape)
        {
            EndHotkeyCapture();
            return;
        }
        if (!HotkeyService.FromKeyEvent(e, out uint mods, out uint vk)) return;

        var s = _settings.Settings;
        bool fps = _capturingHotkey == "fps";
        var target = fps ? _fpsHotkey : _hotkey;

        if (target.Register(mods, vk))
        {
            if (fps) { s.FpsHotkeyMods = mods; s.FpsHotkeyVk = vk; }
            else { s.HotkeyMods = mods; s.HotkeyVk = vk; }
            _settings.Save();
        }
        else
        {
            // Restore the previous binding and say why.
            if (fps) { target.Register(s.FpsHotkeyMods, s.FpsHotkeyVk); FpsHotkeyHint.Text = "that combo is taken — try another"; }
            else { target.Register(s.HotkeyMods, s.HotkeyVk); HotkeyHint.Text = "that combo is taken — try another"; }
        }
        EndHotkeyCapture();
    }

    private void EndHotkeyCapture()
    {
        _capturingHotkey = null;
        var s = _settings.Settings;

        HotkeyText.Text = HotkeyService.Format(s.HotkeyMods, s.HotkeyVk);
        if (HotkeyHint.Text == "Esc to cancel") HotkeyHint.Text = "click to rebind";

        FpsHotkeyText.Text = HotkeyService.Format(s.FpsHotkeyMods, s.FpsHotkeyVk);
        if (FpsHotkeyHint.Text == "Esc to cancel") FpsHotkeyHint.Text = "click to rebind";

        if (_buffer.IsRunning) ReflectBufferState();
    }

    // ---------------- fps overlay ----------------

    private void FpsOverlay_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        // The checkbox and the hotkey drive the same toggle; only act when they disagree so
        // ReflectFpsOverlayState (which writes IsChecked) can't bounce back into here.
        if (FpsOverlayToggle.IsChecked == _settings.Settings.FpsOverlayEnabled) return;
        _toggleFpsOverlay();
    }

    /// <summary>Called by App after the overlay is toggled from the hotkey or the tray.</summary>
    public void ReflectFpsOverlayState(bool on)
    {
        if (FpsOverlayToggle.IsChecked == on) return;
        bool wasLoading = _loading;
        _loading = true;
        FpsOverlayToggle.IsChecked = on;
        _loading = wasLoading;
    }

    // ---------------- output / startup ----------------

    private void ChangeOutput_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Forms.FolderBrowserDialog
        {
            Description = "Choose where saved clips go",
            SelectedPath = _settings.ResolvedOutputDir,
            UseDescriptionForTitle = true,
        };
        if (dlg.ShowDialog() == Forms.DialogResult.OK)
        {
            _settings.Settings.OutputDir = dlg.SelectedPath;
            _settings.Save();
            OutputBox.Text = _settings.ResolvedOutputDir;
        }
    }

    private void OpenOutput_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_settings.ResolvedOutputDir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_settings.ResolvedOutputDir}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private void Startup_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        StartupService.SetEnabled(StartupToggle.IsChecked == true);
    }

    private void ArmOnLaunch_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.Settings.StartBufferOnLaunch = ArmOnLaunchToggle.IsChecked == true;
        _settings.Save();
    }

    private void LastClip_Click(object sender, MouseButtonEventArgs e)
    {
        if (LastClipText.Tag is string path && File.Exists(path))
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
    }

    public void ShowLastClip(string path)
    {
        LastClipText.Text = "★ Saved  " + Path.GetFileName(path);
        LastClipText.Foreground = (Brush)FindResource("AccentBrush");
        LastClipText.Tag = path;
    }

    // ---------------- title bar ----------------

    private void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close(); // OnClosing hides to tray

    // ---------------- window plumbing ----------------

    private void SelectByTag(System.Windows.Controls.ComboBox combo, object value, bool isMic = false)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (Equals(item.Tag, value)) { combo.SelectedItem = item; return; }
        }
        // Fall back to first (e.g. saved mic no longer present).
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private void RestoreWindowBounds()
    {
        var s = _settings.Settings;
        if (s.WinWidth is > 0 && s.WinHeight is > 0)
        {
            Width = s.WinWidth.Value;
            Height = s.WinHeight.Value;
        }
        if (s.WinLeft is { } l && s.WinTop is { } t)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = l;
            Top = t;
        }
    }

    public void PersistWindowBounds()
    {
        if (WindowState != WindowState.Normal) return;
        var s = _settings.Settings;
        s.WinWidth = Width; s.WinHeight = Height;
        s.WinLeft = Left; s.WinTop = Top;
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // X hides to tray; real exit goes through the tray menu.
        e.Cancel = true;
        PersistWindowBounds();
        _settings.Save();
        Hide();
    }
}
