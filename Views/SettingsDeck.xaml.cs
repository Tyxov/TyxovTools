using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using TyxovTools.Audio;
using TyxovTools.Models;
using TyxovTools.Services;

namespace TyxovTools.Views;

/// <summary>
/// The settings deck that rises out of the Game HUD bar. It owns both faces of
/// the deck — the HUD tab that tunes how the bar looks and behaves, and the
/// VOICE tab that drives the voice changer — and it keeps them in step with the
/// stored settings.
///
/// The deck never touches the bar itself: it edits a private copy of the HUD
/// settings and raises <see cref="HudChanged"/>, leaving the overlay to decide
/// how a change lands on the gauges. The same is true of the voice settings,
/// which the deck forwards to the audio engine through <see cref="VoiceChanged"/>
/// so playback stays out of the UI layer.
///
/// Everything the person touches is persisted through the shared
/// <see cref="SettingsService"/>, whose 300 ms debounce keeps a slider drag from
/// hammering the disk. A change is applied to the running app immediately, then
/// written a moment later.
/// </summary>
public partial class SettingsDeck : UserControl
{
    // ── Chrome that sits around the tab content, in device pixels ──────────
    private const double HeaderRow    = 30;   // title / switcher / close
    private const double DividerRow   = 15;   // 4 + 1 + 10
    private const double PaddingSum   = 32;   // 16 top + 16 bottom
    private const double ContentWidth = 420;  // 452 − 2×16

    private const int MeterSegments = 20;

    private static readonly Brush MeterOff = Freeze(Color.FromArgb(0x99, 0x7A, 0x3A, 0x00));
    private static readonly Brush MeterOn  = Freeze(Color.FromRgb(0xFF, 0x6A, 0x00));
    private static readonly Brush MeterHot = Freeze(Color.FromRgb(0xF0, 0x47, 0x5F));
    private static readonly Brush Amber    = Freeze(Color.FromRgb(0xFF, 0xB0, 0x20));

    private readonly SettingsService _settings = SettingsService.Instance;
    private readonly Border[] _meter = new Border[MeterSegments];
    private readonly Dictionary<string, RadioButton> _effectChips = new(StringComparer.Ordinal);

    private HudSettings _hud = new();
    private VoiceSettings _voice = new();

    private VoiceChangerService? _engine;
    private bool _voiceTab;
    private bool _cableFound;

    // Starts true so the handlers stay quiet while the XAML parser is still
    // building the tree (a slider's Minimum/Maximum reassigns Value, which would
    // otherwise fire a change before its label exists). Reload flips it false.
    private bool _loading = true;
    private bool _busy;
    private bool? _startupApplied;

    public SettingsDeck()
    {
        InitializeComponent();

        BuildLevelMeter();
        BuildEffectChips();

        SizeChanged += (_, _) => UpdatePlate();
        Loaded += (_, _) => UpdatePlate();
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Surface the overlay listens to
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>Raised whenever the deck's own height changes: a tab switch, or a status line appearing.</summary>
    public event Action<double>? HeightChanged;

    /// <summary>The person pressed the close X — the deck should fold away, not the app.</summary>
    public event Action? CloseRequested;

    /// <summary>The person pressed Hide — the bar should tuck into the corner.</summary>
    public event Action? HideRequested;

    /// <summary>A HUD preference changed; the overlay applies it to the bar at once.</summary>
    public event Action<HudSettings>? HudChanged;

    /// <summary>A voice preference changed; the overlay hands it to the audio engine.</summary>
    public event Action<VoiceSettings>? VoiceChanged;

    /// <summary>Improve game performance — runs the same boost the Game Space uses.</summary>
    public event Action? ImproveRequested;

    /// <summary>Open Game Space — brings the hub forward.</summary>
    public event Action? OpenGameSpaceRequested;

    /// <summary>Restore defaults — the overlay also rolls back any applied boost.</summary>
    public event Action? RestoreDefaultsRequested;

    /// <summary>Height the deck needs to show the current tab without clipping.</summary>
    public double RequiredHeight
    {
        get
        {
            FrameworkElement panel = _voiceTab ? VoiceTab : HudTab;
            panel.Measure(new Size(ContentWidth, double.PositiveInfinity));
            return HeaderRow + DividerRow + panel.DesiredSize.Height + PaddingSum;
        }
    }

    /// <summary>Locks the boost buttons while a boost or a roll-back is running.</summary>
    public bool Busy
    {
        get => _busy;
        set
        {
            _busy = value;
            ImproveButton.IsEnabled = RestoreButton.IsEnabled = !value;
        }
    }

    /// <summary>Points the deck at the audio engine the overlay owns.</summary>
    public void AttachEngine(VoiceChangerService engine)
    {
        if (ReferenceEquals(_engine, engine)) return;

        if (_engine is not null)
        {
            _engine.LevelChanged -= OnLevelChanged;
            _engine.PropertyChanged -= OnEnginePropertyChanged;
        }

        _engine = engine;
        _engine.LevelChanged += OnLevelChanged;
        _engine.PropertyChanged += OnEnginePropertyChanged;

        UpdateVoiceStatus();
    }

    /// <summary>Reads the stored settings and paints every control from them.</summary>
    public void Reload()
    {
        _settings.Flush();

        var stored = _settings.Load();
        _hud   = stored.Hud.Normalized();
        _voice = stored.Voice.Normalized();

        _loading = true;
        try
        {
            ChipFps.IsChecked = _hud.ShowFps;
            ChipRam.IsChecked = _hud.ShowRam;
            ChipCpu.IsChecked = _hud.ShowCpu;

            OpacitySlider.Value = _hud.GlassOpacity;

            PosLeft.IsChecked   = _hud.Position == "Left";
            PosCenter.IsChecked = _hud.Position == "Center";
            PosRight.IsChecked  = _hud.Position == "Right";
            SetRateSegment(_hud.RefreshSeconds);

            ToggleRedAlert.IsChecked     = _hud.RedAlert;
            ToggleClickThrough.IsChecked = _hud.ClickThrough;
            ToggleStartup.IsChecked      = _hud.StartWithWindows;
            ToggleLock.IsChecked         = _hud.LockPosition;

            ToggleVoiceEnabled.IsChecked = _voice.Enabled;
            ToggleHearMyself.IsChecked   = _voice.HearMyself;
            ToggleNoiseGate.IsChecked    = _voice.NoiseGate;

            PitchSlider.Value  = _voice.Pitch;
            AmountSlider.Value = _voice.Amount;
            GainSlider.Value   = _voice.Gain;
            GateSlider.Value   = _voice.GateThreshold;

            RefreshHudLabels();
            RefreshVoiceLabels();
            SelectEffectChip(_voice.Effect);
            LoadDevices();

            ModeCable.IsChecked  = !IsDirect();
            ModeDirect.IsChecked = IsDirect();
            UpdateHearMyselfState();
        }
        finally
        {
            _loading = false;
        }

        RaiseHeight();
    }

    /// <summary>Shows the HUD tab and reports the height that needs.</summary>
    public void Open()
    {
        if (!TabHud.IsChecked.GetValueOrDefault(true))
        {
            TabHud.IsChecked = true;
        }
        else if (_voiceTab)
        {
            _voiceTab = false;
            HudTab.Visibility   = Visibility.Visible;
            VoiceTab.Visibility = Visibility.Collapsed;
        }

        RaiseHeight();
    }

    /// <summary>Shows a one-line result under the HUD actions (boost outcomes).</summary>
    public void SetStatus(string message)
    {
        HudStatus.Text = message;
        HudStatus.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        RaiseHeight();
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Plate geometry
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Redraws the plate silhouette for the current size: a cut top-left corner of
    /// 10px and a diagonal top-right cut of 20px, matching the bar's shoulder.
    /// </summary>
    private void UpdatePlate()
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 2 || h <= 2) return;

        const double tl = 10, tr = 20;

        var fill = new StreamGeometry();
        using (var ctx = fill.Open())
        {
            ctx.BeginFigure(new Point(tl, 0), true, true);
            ctx.LineTo(new Point(w - tr, 0), true, false);
            ctx.LineTo(new Point(w, tr), true, false);
            ctx.LineTo(new Point(w, h), true, false);
            ctx.LineTo(new Point(0, h), true, false);
            ctx.LineTo(new Point(0, tl), true, false);
        }
        fill.Freeze();
        Plate.Data = fill;

        var edge = new StreamGeometry();
        using (var ctx = edge.Open())
        {
            ctx.BeginFigure(new Point(tl, 0.5), false, true);
            ctx.LineTo(new Point(w - tr, 0.5), true, false);
            ctx.LineTo(new Point(w - 0.5, tr), true, false);
            ctx.LineTo(new Point(w - 0.5, h - 0.5), true, false);
            ctx.LineTo(new Point(0.5, h - 0.5), true, false);
            ctx.LineTo(new Point(0.5, tl), true, false);
        }
        edge.Freeze();
        PlateEdge.Data = edge;
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Build the pieces that are cheaper in code than in markup
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>Twenty slim segments that read as one live input meter.</summary>
    private void BuildLevelMeter()
    {
        for (int i = 0; i < MeterSegments; i++)
        {
            var segment = new Border
            {
                Width = 8,
                Height = 14,
                CornerRadius = new CornerRadius(1),
                Background = MeterOff,
                Margin = new Thickness(0, 0, i == MeterSegments - 1 ? 0 : 3, 0),
            };
            _meter[i] = segment;
            LevelMeter.Children.Add(segment);
        }
    }

    /// <summary>The fifteen voice chips, laid out five across and three down.</summary>
    private void BuildEffectChips()
    {
        var style = (Style)Resources["DeckEffectChip"];

        foreach (string name in EffectCatalog.Names)
        {
            var chip = new RadioButton
            {
                Style = style,
                Content = name,
                Tag = name,
                GroupName = "DeckVoiceEffect",
                IsChecked = false,
            };
            chip.Checked += OnEffectChecked;

            _effectChips[name] = chip;
            EffectsGrid.Children.Add(chip);
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // HUD tab handlers
    // ═════════════════════════════════════════════════════════════════════════

    private void OnTabChecked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded && _loading) { /* still building */ }

        bool voice = ReferenceEquals(sender, TabVoice);
        if (voice == _voiceTab) return;

        _voiceTab = voice;
        HudTab.Visibility   = voice ? Visibility.Collapsed : Visibility.Visible;
        VoiceTab.Visibility = voice ? Visibility.Visible : Visibility.Collapsed;

        _settings.Flush();
        RaiseHeight();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private void OnHideClick(object sender, RoutedEventArgs e) => HideRequested?.Invoke();

    private void OnMetricChip(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        _hud.ShowFps = ChipFps.IsChecked == true;
        _hud.ShowRam = ChipRam.IsChecked == true;
        _hud.ShowCpu = ChipCpu.IsChecked == true;

        Persist();
        HudChanged?.Invoke(_hud);
    }

    private void OnOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        _hud.GlassOpacity = Math.Round(e.NewValue);
        RefreshHudLabels();
        Persist();
        HudChanged?.Invoke(_hud);
    }

    // The scale stepper moves in fixed steps; a slider drag used to fire a
    // change on every pixel, and each one re-rasterised the whole layered
    // overlay, which is what made the panel and the gauges strobe.
    private const double ScaleStep = 5;

    private void OnScaleDownClick(object sender, RoutedEventArgs e) => StepScale(-ScaleStep);

    private void OnScaleUpClick(object sender, RoutedEventArgs e) => StepScale(ScaleStep);

    private void StepScale(double delta)
    {
        if (_loading) return;
        _hud.Scale = Math.Clamp(_hud.Scale + delta, 50, 150);
        RefreshHudLabels();
        Persist();
        HudChanged?.Invoke(_hud);
    }

    private void OnPositionChecked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _hud.Position = (string)((FrameworkElement)sender).Tag;
        Persist();
        HudChanged?.Invoke(_hud);
    }

    private void OnRateChecked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (!double.TryParse((string)((FrameworkElement)sender).Tag, out double seconds)) return;
        _hud.RefreshSeconds = seconds;
        Persist();
        HudChanged?.Invoke(_hud);
    }

    private void OnRedAlertToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _hud.RedAlert = ToggleRedAlert.IsChecked == true;
        Persist();
        HudChanged?.Invoke(_hud);
    }

    private void OnClickThroughToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _hud.ClickThrough = ToggleClickThrough.IsChecked == true;
        Persist();
        HudChanged?.Invoke(_hud);
    }

    private void OnStartupToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _hud.StartWithWindows = ToggleStartup.IsChecked == true;
        Persist();
        HudChanged?.Invoke(_hud);
    }

    private void OnLockToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _hud.LockPosition = ToggleLock.IsChecked == true;
        Persist();
        HudChanged?.Invoke(_hud);
    }

    private void OnImproveClick(object sender, RoutedEventArgs e) => ImproveRequested?.Invoke();

    private void OnRestoreDefaultsClick(object sender, RoutedEventArgs e)
    {
        _settings.ResetDeck();
        _settings.Flush();
        Reload();
        HudChanged?.Invoke(_hud);
        VoiceChanged?.Invoke(_voice);
        SetStatus("Restored the HUD and voice changer to their defaults.");
        RestoreDefaultsRequested?.Invoke();
    }

    private void OnOpenGameSpaceClick(object sender, RoutedEventArgs e) => OpenGameSpaceRequested?.Invoke();

    // ═════════════════════════════════════════════════════════════════════════
    // VOICE tab handlers
    // ═════════════════════════════════════════════════════════════════════════

    private void OnVoiceEnabledToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _voice.Enabled = ToggleVoiceEnabled.IsChecked == true;
        Persist();
        VoiceChanged?.Invoke(_voice);
        UpdateVoiceStatus();
        RaiseHeight();
    }

    /// <summary>
    /// Cable or Direct. Switching changes the shape of the audio chain, so the engine
    /// rebuilds it; every other setting is carried across untouched.
    /// </summary>
    private void OnVoiceModeChecked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        _voice.Mode = ReferenceEquals(sender, ModeDirect) ? "Direct" : "Cable";
        if (IsDirect()) _voice.HearMyself = false;

        _loading = true;
        try
        {
            LoadDevices();
            ToggleHearMyself.IsChecked = _voice.HearMyself;
        }
        finally
        {
            _loading = false;
        }

        UpdateHearMyselfState();
        UpdateVoiceStatus();
        Persist();
        VoiceChanged?.Invoke(_voice);
        RaiseHeight();
    }

    private void OnEffectChecked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        string name = (string)((FrameworkElement)sender).Tag;
        _voice.Effect = name;

        // Choosing a voice snaps the pitch to the value that voice is built
        // around; the slider is free to move again straight after.
        float preset = EffectCatalog.PresetPitch(name);
        _voice.Pitch = preset;
        PitchSlider.Value = preset;

        RefreshVoiceLabels();
        Persist();
        VoiceChanged?.Invoke(_voice);
        UpdateVoiceStatus();
    }

    private void OnPitchChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        _voice.Pitch = Math.Round(e.NewValue);
        RefreshVoiceLabels();
        Persist();
        VoiceChanged?.Invoke(_voice);
    }

    private void OnAmountChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        _voice.Amount = Math.Round(e.NewValue);
        RefreshVoiceLabels();
        Persist();
        VoiceChanged?.Invoke(_voice);
    }

    private void OnGainChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        _voice.Gain = Math.Round(e.NewValue);
        RefreshVoiceLabels();
        Persist();
        VoiceChanged?.Invoke(_voice);
    }

    private void OnGateChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        _voice.GateThreshold = Math.Round(e.NewValue);
        RefreshVoiceLabels();
        Persist();
        VoiceChanged?.Invoke(_voice);
    }

    private void OnHearMyselfToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        if (IsDirect())
        {
            // The toggle is disabled here, but a stray activation must not put the
            // monitor back on and double the voice coming out of the speakers.
            ToggleHearMyself.IsChecked = false;
            return;
        }

        _voice.HearMyself = ToggleHearMyself.IsChecked == true;
        Persist();
        VoiceChanged?.Invoke(_voice);
    }

    private void OnNoiseGateToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _voice.NoiseGate = ToggleNoiseGate.IsChecked == true;
        Persist();
        VoiceChanged?.Invoke(_voice);
    }

    private void OnMicChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (MicCombo.SelectedItem is not VoiceDevice device) return;

        _voice.MicrophoneId = device.Id;
        Persist();
        VoiceChanged?.Invoke(_voice);
    }

    private void OnOutputChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (OutputCombo.SelectedItem is not VoiceDevice device) return;

        _voice.OutputId = device.Id;
        Persist();
        VoiceChanged?.Invoke(_voice);
        if (IsDirect()) RefreshModeNotice();
        UpdateVoiceStatus();
    }

    private void OnTestVoiceClick(object sender, RoutedEventArgs e) => _engine?.PlayTest();

    private void OnOpenCablePageClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://vb-audio.com/Cable/") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SettingsDeck] Could not open the cable page: {ex.Message}");
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Engines → deck
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>Lights the meter from the engine's smoothed peak.</summary>
    private void OnLevelChanged(float level)
    {
        int lit = (int)Math.Round(Math.Clamp(level, 0f, 1f) * MeterSegments);

        for (int i = 0; i < MeterSegments; i++)
        {
            bool on  = i < lit;
            bool hot = i >= MeterSegments - 2;   // the top tenth reads as a warning

            _meter[i].Background = on ? (hot ? MeterHot : MeterOn) : MeterOff;
        }
    }

    private void OnEnginePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VoiceChangerService.Status))
            UpdateVoiceStatus();
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Small helpers
    // ═════════════════════════════════════════════════════════════════════════

    private void Persist()
    {
        var settings = _settings.Load();
        settings.Hud   = _hud;
        settings.Voice = _voice;
        _settings.SaveDebounced(settings);
    }

    private void RefreshHudLabels()
    {
        OpacityValue.Text = $"{_hud.GlassOpacity:0}%";
        ScaleValue.Text   = $"{_hud.Scale:0}%";
        ScaleDown.IsEnabled = _hud.Scale > 50;
        ScaleUp.IsEnabled   = _hud.Scale < 150;
    }

    private void RefreshVoiceLabels()
    {
        PitchValue.Text  = $"{_voice.Pitch:+0;-0;0} st";
        AmountValue.Text = $"{_voice.Amount:0}%";
        GainValue.Text   = $"{_voice.Gain:0}%";
        GateValue.Text   = $"{_voice.GateThreshold:0} dB";
    }

    private void SetRateSegment(double seconds)
    {
        RateHalf.IsChecked = Math.Abs(seconds - 0.5) < 0.01;
        RateOne.IsChecked  = Math.Abs(seconds - 1.0) < 0.01;
        RateTwo.IsChecked  = Math.Abs(seconds - 2.0) < 0.01;
    }

    private void SelectEffectChip(string name)
    {
        if (!_effectChips.TryGetValue(name, out var chip))
            _effectChips.TryGetValue("Normal", out chip);

        if (chip is not null) chip.IsChecked = true;
    }

    /// <summary>
    /// Fills both device lists for the current mode. Cable mode aims at the virtual
    /// cable; Direct mode aims at the speakers, because the cable is exactly what it
    /// is bypassing. If the cable is missing, the slot under the mode switch explains
    /// what to install.
    /// </summary>
    private void LoadDevices()
    {
        var microphones = VoiceChangerService.GetMicrophones();
        var outputs     = VoiceChangerService.GetOutputs();
        var cable       = VoiceChangerService.FindVirtualCable();

        _cableFound = cable is not null;

        MicCombo.DisplayMemberPath    = "Name";
        OutputCombo.DisplayMemberPath = "Name";

        MicCombo.ItemsSource    = microphones;
        OutputCombo.ItemsSource = outputs;

        bool direct = IsDirect();
        OutputLabel.Text = direct ? "Output (speakers)" : "Output (virtual cable)";

        MicCombo.SelectedItem = Pick(microphones, _voice.MicrophoneId)
                                ?? microphones.FirstOrDefault(m => m.IsDefault)
                                ?? microphones.FirstOrDefault();

        var stored = Pick(outputs, _voice.OutputId);
        if (direct && stored is not null && IsCable(stored)) stored = null;

        OutputCombo.SelectedItem = direct
            ? stored ?? outputs.FirstOrDefault(o => o.IsDefault) ?? outputs.FirstOrDefault()
            : stored ?? cable ?? outputs.FirstOrDefault();

        if (MicCombo.SelectedItem is VoiceDevice mic)    _voice.MicrophoneId = mic.Id;
        if (OutputCombo.SelectedItem is VoiceDevice outDev) _voice.OutputId  = outDev.Id;

        UpdateNotices();
    }

    private static VoiceDevice? Pick(IReadOnlyList<VoiceDevice> devices, string id) =>
        string.IsNullOrEmpty(id) ? null : devices.FirstOrDefault(d => d.Id == id);

    private bool IsDirect() =>
        string.Equals(_voice.Mode, "Direct", StringComparison.OrdinalIgnoreCase);

    private static bool IsCable(VoiceDevice device) =>
        device.Name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The one slot under the mode switch carries whichever notice the mode needs:
    /// the direct-mode warning, or the missing-cable notice in cable mode. The two
    /// never show together, and in cable mode with a cable present the slot collapses.
    /// </summary>
    private void UpdateNotices()
    {
        if (IsDirect())
        {
            ModeNotice.Visibility  = Visibility.Visible;
            CableBanner.Visibility = Visibility.Collapsed;
            RefreshModeNotice();
            return;
        }

        ModeNotice.Visibility  = Visibility.Collapsed;
        CableBanner.Visibility = _cableFound ? Visibility.Collapsed : Visibility.Visible;
        CableText.Text = "Virtual audio cable not found. Install VB-CABLE, then set your game's " +
                         "microphone to CABLE Output.";
    }

    /// <summary>
    /// Rewrites the direct-mode warning. The opening three lines are fixed; a speaker
    /// that is really a headphone adds a fourth, because then the game's microphone
    /// would hear nothing at all.
    /// </summary>
    private void RefreshModeNotice()
    {
        ModeNoticeText.Inlines.Clear();
        ModeNoticeText.Inlines.Add(new Run(
            "No cable needed. Your changed voice plays through the speakers and the game's mic " +
            "picks it up. Background voices and sounds change too, your real voice leaks, and it " +
            "echoes. "));
        ModeNoticeText.Inlines.Add(new Run("Speakers only.") { Foreground = Amber });

        if (HeadphonesSelected())
        {
            ModeNoticeText.Inlines.Add(new LineBreak());
            ModeNoticeText.Inlines.Add(new Run(
                "Headphones selected: the game's mic will not hear your changed voice."));
        }
    }

    private bool HeadphonesSelected() =>
        OutputCombo.SelectedItem is VoiceDevice device &&
        (device.Name.Contains("headphone", StringComparison.OrdinalIgnoreCase) ||
         device.Name.Contains("headset", StringComparison.OrdinalIgnoreCase) ||
         device.Name.Contains("earphone", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Hear-myself would play the voice a second time in Direct mode, where the output
    /// is already going back into the room, so it is locked off there.
    /// </summary>
    private void UpdateHearMyselfState()
    {
        bool direct = IsDirect();

        ToggleHearMyself.IsEnabled = !direct;
        ToggleHearMyself.ToolTip = direct
            ? "Not available in Direct mode - it would play your voice twice."
            : null;
        HearMyselfLabel.Opacity = direct ? 0.55 : 1.0;
    }

    private void UpdateVoiceStatus()
    {
        // A device problem outranks the tidy summary — it is the thing the
        // person needs to see.
        if (_engine is { } engine && engine.Status is not ("Stopped" or "Running"))
        {
            VoiceStatus.Text = engine.Status;
            return;
        }

        int latency = _engine?.LatencyMilliseconds ?? 42;
        int sampleRate = _engine?.SampleRate ?? 48000;

        VoiceStatus.Text = $"Latency ~{latency} ms | {sampleRate / 1000} kHz | " +
                           $"Mic > {_voice.Effect} > {(IsDirect() ? "Speakers" : "CABLE")}";
    }

    private void RaiseHeight() => HeightChanged?.Invoke(RequiredHeight);

    private static Brush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
