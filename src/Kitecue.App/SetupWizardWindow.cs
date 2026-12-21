using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Kitecue.Audio;
using Kitecue.Core;
using Kitecue.Providers;
using Kitecue.Windows;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfButton = System.Windows.Controls.Button;
using WpfColor = System.Windows.Media.Color;
using WpfComboBox = System.Windows.Controls.ComboBox;
using WpfPasswordBox = System.Windows.Controls.PasswordBox;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace Kitecue.App;

/// <summary>
/// 5-step first-run Setup Wizard (persists each step, Back/Skip/Retry, local-only option):
/// 1. Shortcut & English language
/// 2. Microphone selection, live meter, and "Can you hear me?" local test
/// 3. Model provider choice (OpenRouter OR Bedrock Mantle independently, or skip for local-only)
/// 4. Target window & session permission scope
/// 5. Try "Show me where to type" in safe Practice window
/// </summary>
public sealed class SetupWizardWindow : Window
{
    private readonly KitecueSettings _settings;
    private readonly DpapiCredentialStore _credentials;
    private readonly ContentControl _stepHost;
    private readonly TextBlock _stepHeader;
    private readonly WpfButton _btnBack;
    private readonly WpfButton _btnSkip;
    private readonly WpfButton _btnNext;
    private int _step = 1;

    private readonly SolidColorBrush _ink = new(WpfColor.FromRgb(0x10, 0x17, 0x2A));
    private readonly SolidColorBrush _surface = new(WpfColor.FromRgb(0x18, 0x22, 0x3C));
    private readonly SolidColorBrush _mint = new(WpfColor.FromRgb(0x45, 0xDD, 0xBD));
    private readonly SolidColorBrush _paleMint = new(WpfColor.FromRgb(0xBC, 0xF9, 0xEA));
    private readonly SolidColorBrush _peach = new(WpfColor.FromRgb(0xFF, 0xA4, 0x77));

    public SetupWizardWindow(KitecueSettings settings, DpapiCredentialStore credentials)
    {
        _settings = settings;
        _credentials = credentials;
        Title = "Welcome to Kitecue — Setup";
        Width = 660;
        Height = 470;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = _ink;
        Foreground = WpfBrushes.White;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable, Segoe UI");

        _stepHeader = new TextBlock { FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = _paleMint, Margin = new Thickness(0, 0, 0, 12) };
        _stepHost = new ContentControl();

        _btnBack = MakeButton("Back", _surface, WpfBrushes.White);
        _btnBack.Click += (_, _) => { if (_step > 1) { _step--; RenderStep(); } };
        AutomationProperties.SetName(_btnBack, "Previous setup step");

        _btnSkip = MakeButton("Skip step", _surface, _paleMint);
        _btnSkip.Click += (_, _) => AdvanceStep();
        AutomationProperties.SetName(_btnSkip, "Skip this setup step");

        _btnNext = MakeButton("Next", _mint, _ink);
        _btnNext.FontWeight = FontWeights.Bold;
        _btnNext.Click += (_, _) => AdvanceStep();
        AutomationProperties.SetName(_btnNext, "Next setup step");

        var footer = new DockPanel { Margin = new Thickness(0, 16, 0, 0) };
        var rightBtns = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        rightBtns.Children.Add(_btnSkip);
        rightBtns.Children.Add(_btnNext);
        DockPanel.SetDock(rightBtns, Dock.Right);
        footer.Children.Add(rightBtns);
        footer.Children.Add(_btnBack);

        var root = new DockPanel { Margin = new Thickness(24) };
        DockPanel.SetDock(_stepHeader, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(_stepHeader);
        root.Children.Add(footer);
        root.Children.Add(_stepHost);
        Content = root;

        _step = Math.Clamp(_settings.SetupStepCompleted + 1, 1, 5);
        RenderStep();
    }

    private void AdvanceStep()
    {
        _settings.SetupStepCompleted = Math.Max(_settings.SetupStepCompleted, _step);
        if (_step >= 5)
        {
            _settings.SetupCompleted = true;
            SettingsStore.Save(_settings);
            Close();
            return;
        }
        SettingsStore.Save(_settings);
        _step++;
        RenderStep();
    }

    private void RenderStep()
    {
        _btnBack.IsEnabled = _step > 1;
        _btnNext.Content = _step == 5 ? "Finish Setup" : "Next";
        _btnSkip.Visibility = _step == 5 ? Visibility.Collapsed : Visibility.Visible;

        _stepHost.Content = _step switch
        {
            1 => BuildStep1Shortcut(),
            2 => BuildStep2Microphone(),
            3 => BuildStep3Provider(),
            4 => BuildStep4Permissions(),
            _ => BuildStep5Practice()
        };
    }

    private UIElement BuildStep1Shortcut()
    {
        _stepHeader.Text = "Step 1 of 5 · Shortcut & Language";
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock
        {
            Text = "Kitecue starts locally with zero cloud calls required. Choose your push-to-talk shortcut and language.",
            Foreground = new SolidColorBrush(WpfColor.FromRgb(0xCB, 0xD5, 0xE1)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14)
        });
        sp.Children.Add(new TextBlock { Text = $"Talk shortcut: {_settings.TalkHotkeyLabel}", Foreground = _mint, FontSize = 14, FontWeight = FontWeights.SemiBold });
        sp.Children.Add(new TextBlock { Text = $"Emergency Stop shortcut: {_settings.StopHotkeyLabel}", Foreground = _peach, FontSize = 14, Margin = new Thickness(0, 6, 0, 12) });
        sp.Children.Add(new TextBlock { Text = "Language: English (en) — local Whisper recognition ready.", Foreground = _paleMint });
        return sp;
    }

    private UIElement BuildStep2Microphone()
    {
        _stepHeader.Text = "Step 2 of 5 · Microphone Check";
        var sp = new StackPanel();
        var devs = WasapiAudioSource.EnumerateCaptureDevices();
        var combo = new WpfComboBox { Margin = new Thickness(0, 6, 0, 10) };
        AutomationProperties.SetName(combo, "Select microphone");
        foreach (var d in devs) combo.Items.Add(d.FriendlyName);
        if (devs.Count > 0) combo.SelectedIndex = 0;

        var status = new TextBlock { Text = "Click Test Microphone to measure a short 2-second local level check (no audio saved or uploaded).", Foreground = _paleMint, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        var btnTest = MakeButton("Can you hear me? (2s local test)", _mint, _ink);
        btnTest.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
        btnTest.Click += async (_, _) =>
        {
            if (combo.SelectedIndex < 0 || combo.SelectedIndex >= devs.Count) return;
            var dev = devs[combo.SelectedIndex];
            _settings.SelectedMicDeviceId = dev.DeviceId;
            _settings.SelectedMicName = dev.FriendlyName;
            status.Text = $"Listening locally on {dev.FriendlyName}...";
            await using var mic = new WasapiAudioSource(new SystemClock());
            double peakDb = -96;
            bool clipped = false;
            mic.MetricsUpdated += m => { if (m.RmsDb > peakDb) peakDb = m.RmsDb; if (m.IsClipping) clipped = true; };
            try
            {
                await mic.StartAsync(dev.DeviceId, CancellationToken.None);
                await Task.Delay(2000);
                await mic.StopAsync();
                string diag = clipped ? "CLIPPING (lower mic gain)" : peakDb < -55 ? "SILENT (check mute switch)" : peakDb < -38 ? "LOW VOLUME" : "GOOD LEVEL";
                status.Text = $"Measured {peakDb:0.0} dBFS on {dev.FriendlyName} — {diag}. Zero audio uploaded.";
            }
            catch (Exception ex) { status.Text = $"Error: {ex.Message}"; }
        };

        sp.Children.Add(new TextBlock { Text = "Choose your command microphone (system playback devices are excluded):", TextWrapping = TextWrapping.Wrap });
        sp.Children.Add(combo);
        sp.Children.Add(btnTest);
        sp.Children.Add(status);
        return sp;
    }

    private UIElement BuildStep3Provider()
    {
        _stepHeader.Text = "Step 3 of 5 · Model Provider (Optional)";
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock
        {
            Text = "Enter EITHER an OpenRouter key OR an Amazon Bedrock Mantle API key. Neither requires the other. Keys are stored locally encrypted with Windows DPAPI. Skip to stay local-only.",
            Foreground = new SolidColorBrush(WpfColor.FromRgb(0xCB, 0xD5, 0xE1)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        });

        var orBox = new WpfPasswordBox { Height = 28, Margin = new Thickness(0, 4, 0, 8) };
        AutomationProperties.SetName(orBox, "OpenRouter API key");
        var mantleBox = new WpfPasswordBox { Height = 28, Margin = new Thickness(0, 4, 0, 6) };
        AutomationProperties.SetName(mantleBox, "Amazon Bedrock Mantle API key");
        var regionCombo = new WpfComboBox { Margin = new Thickness(0, 2, 0, 8) };
        foreach (var r in BedrockMantleProvider.SupportedRegions) regionCombo.Items.Add(r);
        regionCombo.SelectedItem = _settings.MantleRegion;

        var msg = new TextBlock { Foreground = _mint, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        var btnSave = MakeButton("Save key(s) securely (DPAPI)", _mint, _ink);
        btnSave.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
        btnSave.Click += (_, _) =>
        {
            int saved = 0;
            if (!string.IsNullOrWhiteSpace(orBox.Password))
            {
                _credentials.SaveSecret("openrouter_api_key", orBox.Password.Trim());
                orBox.Clear();
                _settings.ActivePlannerProvider = "openrouter";
                _settings.LocalOnlyMode = false;
                saved++;
            }
            if (!string.IsNullOrWhiteSpace(mantleBox.Password))
            {
                var (ok, err) = BedrockMantleProvider.ValidateBedrockBearerKey(mantleBox.Password);
                if (!ok) { msg.Foreground = _peach; msg.Text = err ?? "Invalid key format."; return; }
                _credentials.SaveSecret("bedrock_mantle_api_key", mantleBox.Password.Trim());
                mantleBox.Clear();
                _settings.MantleRegion = regionCombo.SelectedItem?.ToString() ?? "us-east-1";
                _settings.ActivePlannerProvider = "bedrock-mantle";
                _settings.LocalOnlyMode = false;
                saved++;
            }
            SettingsStore.Save(_settings);
            msg.Foreground = _mint;
            msg.Text = saved > 0 ? $"Saved {saved} key(s) encrypted with DPAPI." : "No key entered — staying in local-only mode.";
        };

        sp.Children.Add(new TextBlock { Text = "OpenRouter API Key (masked):" });
        sp.Children.Add(orBox);
        sp.Children.Add(new TextBlock { Text = "Amazon Bedrock Mantle API Key (masked, not IAM AKIA/ASIA):" });
        sp.Children.Add(mantleBox);
        sp.Children.Add(new TextBlock { Text = "Bedrock Mantle AWS Region:" });
        sp.Children.Add(regionCombo);
        sp.Children.Add(btnSave);
        sp.Children.Add(msg);
        return sp;
    }

    private UIElement BuildStep4Permissions()
    {
        _stepHeader.Text = "Step 4 of 5 · Window & Permissions";
        var sp = new StackPanel();
        var chk = new System.Windows.Controls.CheckBox
        {
            Content = "Allow routine actions in approved apps for this session",
            IsChecked = _settings.SessionRoutineAllowed,
            Foreground = _paleMint,
            Margin = new Thickness(0, 8, 0, 12)
        };
        chk.Checked += (_, _) => _settings.SessionRoutineAllowed = true;
        chk.Unchecked += (_, _) => _settings.SessionRoutineAllowed = false;

        sp.Children.Add(new TextBlock
        {
            Text = "You remain in control. Password fields, UAC prompts, and destructive actions like exporting/rendering always stay protected. Emergency Stop (Ctrl+Alt+Backspace) works immediately at all times.",
            Foreground = new SolidColorBrush(WpfColor.FromRgb(0xCB, 0xD5, 0xE1)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });
        sp.Children.Add(chk);
        return sp;
    }

    private UIElement BuildStep5Practice()
    {
        _stepHeader.Text = "Step 5 of 5 · Try the Safe Practice App";
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock
        {
            Text = "Open the safe Kitecue Practice window and try saying or typing \"Show me where to type\", \"Click it\", or \"Stop\".",
            Foreground = new SolidColorBrush(WpfColor.FromRgb(0xCB, 0xD5, 0xE1)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14)
        });
        var btnOpen = MakeButton("Open Practice Window", _mint, _ink);
        btnOpen.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
        btnOpen.Click += (_, _) =>
        {
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
                Process.Start(new ProcessStartInfo(exe, "--practice") { UseShellExecute = false });
        };
        sp.Children.Add(btnOpen);
        return sp;
    }

    private static WpfButton MakeButton(string text, WpfBrush bg, WpfBrush fg) => new()
    {
        Content = text,
        Background = bg,
        Foreground = fg,
        BorderThickness = new Thickness(0),
        Padding = new Thickness(14, 7, 14, 7),
        Margin = new Thickness(0, 0, 8, 0),
        FontSize = 13
    };
}
