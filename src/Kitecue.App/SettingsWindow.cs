using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Kitecue.Audio;
using Kitecue.Core;
using Kitecue.Providers;
using Kitecue.Windows;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfButton = System.Windows.Controls.Button;
using WpfColor = System.Windows.Media.Color;
using WpfComboBox = System.Windows.Controls.ComboBox;
using WpfPasswordBox = System.Windows.Controls.PasswordBox;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace Kitecue.App;

public sealed partial class SettingsWindow : Window
{
    private readonly KitecueSettings _settings;
    private readonly DpapiCredentialStore _credentials;
    private readonly CapabilityStore _capStore;
    private readonly SessionUsageTracker _usage;
    private readonly ModelCapabilityResolver _capResolver;

    private readonly SolidColorBrush _ink = new(WpfColor.FromRgb(0xFA, 0xFB, 0xFD));
    private readonly SolidColorBrush _surface = new(WpfColor.FromRgb(0xE7, 0xEF, 0xF3));
    private readonly SolidColorBrush _mint = new(WpfColor.FromRgb(0x00, 0x68, 0x5F));
    private readonly SolidColorBrush _paleMint = new(WpfColor.FromRgb(0x17, 0x23, 0x39));
    private readonly SolidColorBrush _peach = new(WpfColor.FromRgb(0x97, 0x35, 0x28));

    public SettingsWindow(
        KitecueSettings settings,
        DpapiCredentialStore credentials,
        CapabilityStore? capStore = null,
        SessionUsageTracker? usage = null)
    {
        Closed += (_, _) => _accountJob?.Cancel();
        _settings = settings;
        _credentials = credentials;
        _capStore = capStore ?? new CapabilityStore();
        _usage = usage ?? new SessionUsageTracker();
        _capResolver = new ModelCapabilityResolver(_capStore, new SystemClock());

        Title = "Kitecue 0.6.1  ·  Settings";
        Width = Math.Min(720, SystemParameters.WorkArea.Width);
        Height = Math.Min(735, SystemParameters.WorkArea.Height);
        FontSize = 14;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/Kitecue;component/SettingsTheme.xaml", UriKind.Relative) });
        Background = new LinearGradientBrush(WpfColor.FromRgb(222,241,240),WpfColor.FromRgb(233,236,246),58);
        Foreground = _paleMint;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable, Segoe UI");

        var tabs = new System.Windows.Controls.TabControl { Margin = new Thickness(18,6,18,12), Background = _ink, BorderThickness = new Thickness(0) };

        tabs.Items.Add(MakeTab("Voice", BuildVoicePage()));
        tabs.Items.Add(MakeTab("Models", BuildModelsPage()));
        tabs.Items.Add(MakeTab("Permissions & Agent", BuildPermissionsPage()));
        tabs.Items.Add(MakeTab("Shortcuts", BuildGeneralPage()));
        tabs.Items.Add(MakeTab("Diagnostics", BuildDiagnosticsPage()));

        var btnSave = new WpfButton
        {
            Content = "Save settings",
            Background = _mint,
            Foreground = _ink,
            FontWeight = FontWeights.Bold,
            Padding = new Thickness(18, 8, 18, 8),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new Thickness(0, 0, 12, 12)
        };
        btnSave.Click += (_, _) => { SettingsStore.Save(_settings); Close(); };

        var dock = new DockPanel();
        var title = new StackPanel { Orientation=System.Windows.Controls.Orientation.Horizontal, Margin=new Thickness(22,15,18,7) };
        title.Children.Add(new System.Windows.Controls.Image { Source=new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/Assets/Kitecue.png")), Width=34, Height=34 });
        title.Children.Add(new TextBlock { Text="Kitecue", FontSize=22, FontWeight=FontWeights.SemiBold, Margin=new Thickness(10,1,12,0), Foreground=_paleMint });
        title.Children.Add(new TextBlock { Text="Settings", Foreground=new SolidColorBrush(WpfColor.FromRgb(64,85,103)), VerticalAlignment=VerticalAlignment.Center });
        DockPanel.SetDock(title,Dock.Top);
        dock.Children.Add(title);
        var footer = new DockPanel {Margin=new Thickness(22,0,6,0)};
        DockPanel.SetDock(footer,Dock.Bottom);
        dock.Children.Add(footer);
        DockPanel.SetDock(btnSave,Dock.Right);
        footer.Children.Add(btnSave);
        footer.Children.Add(Label("Use the ••• menu on the floating bar to size and position replies."));

        dock.Children.Add(tabs);
        Content = dock;
    }

    private static TabItem MakeTab(string header, UIElement content)
    {
        var item = new TabItem
        {
            Header = header, Padding = new Thickness(12, 8, 12, 8), Foreground = WpfBrushes.Black,
            Content = new ScrollViewer { Content = content, Padding = new Thickness(14), VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
        AutomationProperties.SetName(item, $"{header} settings");
        return item;
    }

    private UIElement BuildPermissionsPage()
    {
        var sp = new StackPanel();
        sp.Children.Add(Header("Session Permissions & Desktop Agent"));
        sp.Children.Add(Label("Choose how much desktop control Kitecue has during your session. Consequential actions (permanent delete, overwrite, send/publish, payments, security changes, closing unsaved work) always require explicit confirmation."));

        sp.Children.Add(SubHeader("Session authorization level"));
        var permCombo = new WpfComboBox { Padding = new Thickness(8), Margin = new Thickness(0, 4, 0, 8) };
        permCombo.Items.Add("1. View only (inspect & point without clicking or typing)");
        permCombo.Items.Add("2. Control selected applications (listed below)");
        permCombo.Items.Add("3. Allow routine desktop actions across applications for this session");
        permCombo.SelectedIndex = _settings.PermissionMode switch
        {
            SessionPermissionMode.ViewOnly => 0,
            SessionPermissionMode.AllowRoutineAcrossApps => 2,
            _ => 1
        };
        permCombo.SelectionChanged += (_, _) =>
        {
            _settings.PermissionMode = permCombo.SelectedIndex switch
            {
                0 => SessionPermissionMode.ViewOnly,
                2 => SessionPermissionMode.AllowRoutineAcrossApps,
                _ => SessionPermissionMode.SelectedApps
            };
        };
        sp.Children.Add(permCombo);

        sp.Children.Add(Label("Selected applications (comma-separated process names):"));
        var appsBox = new WpfTextBox { Text = _settings.AllowedAppsCsv, Background = _surface, Foreground = _paleMint, Padding = new Thickness(6), Margin = new Thickness(0, 2, 0, 10) };
        appsBox.TextChanged += (_, _) => _settings.AllowedAppsCsv = appsBox.Text.Trim();
        sp.Children.Add(appsBox);

        sp.Children.Add(SubHeader("Agent limits & animation"));
        var actionsRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 6) };
        actionsRow.Children.Add(new TextBlock { Text = "Max actions per task:", VerticalAlignment = VerticalAlignment.Center, Width = 190 });
        var maxActBox = new WpfTextBox { Text = _settings.MaxActionsPerTask.ToString(), Width = 70, Background = _surface, Padding = new Thickness(5) };
        maxActBox.TextChanged += (_, _) => { if (int.TryParse(maxActBox.Text, out int v) && v is >= 1 and <= 100) _settings.MaxActionsPerTask = v; };
        actionsRow.Children.Add(maxActBox);
        sp.Children.Add(actionsRow);

        var reqRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 6) };
        reqRow.Children.Add(new TextBlock { Text = "Max session AI requests:", VerticalAlignment = VerticalAlignment.Center, Width = 190 });
        var maxReqBox = new WpfTextBox { Text = _settings.MaxSessionRequests.ToString(), Width = 70, Background = _surface, Padding = new Thickness(5) };
        maxReqBox.TextChanged += (_, _) => { if (int.TryParse(maxReqBox.Text, out int v) && v is >= 5 and <= 1000) _settings.MaxSessionRequests = v; };
        reqRow.Children.Add(maxReqBox);
        sp.Children.Add(reqRow);

        sp.Children.Add(Label("Assistant pointer speed:"));
        var speedCombo = new WpfComboBox { Padding = new Thickness(7), Margin = new Thickness(0, 2, 0, 10) };
        speedCombo.Items.Add("Fast");
        speedCombo.Items.Add("Balanced");
        speedCombo.Items.Add("Deliberate");
        speedCombo.SelectedIndex = _settings.PointerSpeed switch { PointerSpeed.Fast => 0, PointerSpeed.Deliberate => 2, _ => 1 };
        speedCombo.SelectionChanged += (_, _) =>
        {
            _settings.PointerSpeed = speedCombo.SelectedIndex switch { 0 => PointerSpeed.Fast, 2 => PointerSpeed.Deliberate, _ => PointerSpeed.Balanced };
        };
        sp.Children.Add(speedCombo);

        var snap = _usage.GetSnapshot();
        sp.Children.Add(SubHeader("Current session usage"));
        sp.Children.Add(Label($"Requests: {snap.RequestCount} / {snap.MaxRequestsCap}   ·   Tokens: {snap.PromptTokens} in / {snap.CompletionTokens} out   ·   Est. cost: ${snap.EstimatedCostUsd:0.0000}"));
        return sp;
    }

    private UIElement BuildGeneralPage()
    {
        var sp = new StackPanel();
        sp.Children.Add(Header("Shortcuts"));
        sp.Children.Add(Label($"Talk Shortcut: {_settings.TalkHotkeyLabel}"));
        sp.Children.Add(Label($"Emergency Stop Shortcut: {_settings.StopHotkeyLabel}"));
        sp.Children.Add(Label($"Language: {_settings.Language} (English)"));
        sp.Children.Add(Label("Manual mouse movement or keyboard input during automation pauses Kitecue immediately."));
        sp.Children.Add(Label("Startup: Manual launch only (no automatic autostart configured)."));
        return sp;
    }

    private CancellationTokenSource? _test;
    public void StopListening() => _test?.Cancel();

    private UIElement BuildVoicePage()
    {
        var sp = new StackPanel();
        sp.Children.Add(Header("Microphone & voice"));
        sp.Children.Add(Label("Speak naturally without memorizing commands. Speech recognition runs locally on this PC via Whisper."));
        sp.Children.Add(SubHeader("Microphone"));
        var devices = WasapiAudioSource.EnumerateCaptureDevices();
        var picker = new WpfComboBox { Padding = new Thickness(9), Margin = new Thickness(0, 4, 0, 6) };
        picker.Items.Add("Use Windows default microphone");
        foreach (var d in devices) picker.Items.Add(d.FriendlyName);
        int idx = devices.ToList().FindIndex(d => d.DeviceId == _settings.SelectedMicDeviceId);
        picker.SelectedIndex = idx + 1;
        if (_settings.SelectedMicDeviceId != null && idx < 0)
        {
            picker.Items.Add("Disconnected — choose a microphone");
            picker.SelectedIndex = devices.Count + 1;
        }
        picker.SelectionChanged += (_, _) =>
        {
            var d = devices.ElementAtOrDefault(picker.SelectedIndex - 1);
            _settings.SelectedMicDeviceId = d?.DeviceId;
            _settings.SelectedMicName = d?.FriendlyName;
        };
        sp.Children.Add(picker);
        var test = Btn("Test microphone");
        var report = Label("Speak after clicking Test microphone. You’ll see the words I recognize.");
        var meter = new System.Windows.Controls.ProgressBar { Height = 7, Margin = new Thickness(0, 8, 0, 6), Foreground = _mint };
        var row = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        row.Children.Add(test);
        sp.Children.Add(row);
        sp.Children.Add(meter);
        sp.Children.Add(report);
        var cancel = new CancellationTokenSource();
        Closed += (_, _) => cancel.Cancel();
        sp.IsVisibleChanged += (_, _) => { if (!sp.IsVisible) cancel.Cancel(); };
        bool running = false;
        test.Click += async (_, _) =>
        {
            if (running) { cancel.Cancel(); return; }
            running = true;
            cancel.Dispose();
            _test = cancel = new CancellationTokenSource();
            var token = cancel.Token;
            test.Content = "Stop test";
            picker.IsEnabled = false;
            report.Text = "Starting microphone…";
            bool capturing = true;
            var start = new Progress<string>(name => { if (capturing) report.Text = "Listening on " + name; });
            var level = new Progress<double>(db => { if (capturing) meter.Value = Math.Clamp((db + 65) * 1.7, 0, 100); });
            try
            {
                var result = await Task.Run(async () =>
                {
                    await using var mic = new WasapiAudioSource(new SystemClock());
                    return await VoiceTurn.ListenAsync(mic, _settings, start, level, () => Dispatcher.InvokeAsync(() =>
                    {
                        capturing = false;
                        report.Text = "Microphone off. Transcribing…";
                    }), token);
                }, token);
                report.Text = "I heard: “" + result.Text + "”";
            }
            catch (OperationCanceledException) { report.Text = "Test stopped."; }
            catch (Exception ex) { report.Text = "Microphone test failed. " + ex.Message; }
            finally
            {
                capturing = false;
                _test = null;
                running = false;
                test.Content = "Test microphone";
                picker.IsEnabled = true;
                meter.Value = 0;
            }
        };

        sp.Children.Add(SubHeader("Listening style"));
        var listenMode = new WpfComboBox { Padding = new Thickness(8), Margin = new Thickness(0, 4, 0, 8) };
        listenMode.Items.Add("Click-to-talk (single request per click or hotkey)");
        listenMode.Items.Add("Push-to-talk (hotkey activated)");
        listenMode.Items.Add("Hands-free · listen until I stop the session");
        listenMode.SelectedIndex = _settings.ListeningMode switch
        {
            "PushToTalk" => 1,
            "ContinuousEchoGated" => 2,
            _ => 0
        };
        listenMode.SelectionChanged += (_, _) =>
        {
            _settings.ListeningMode = listenMode.SelectedIndex switch { 1 => "PushToTalk", 2 => "ContinuousEchoGated", _ => "ClickToTalk" };
        };
        sp.Children.Add(listenMode);
        sp.Children.Add(SubHeader("Pause before acting"));
        var pause = new WpfComboBox { Padding = new Thickness(8), Margin = new Thickness(0,4,0,8) };
        pause.Items.Add("Quick · 0.9 seconds");
        pause.Items.Add("Natural · 1.4 seconds");
        pause.Items.Add("More time · 2.2 seconds");
        pause.SelectedIndex = _settings.SpeechPauseMs switch { 900 => 0, 2200 => 2, _ => 1 };
        pause.SelectionChanged += (_, _) => _settings.SpeechPauseMs = pause.SelectedIndex switch { 0 => 900, 2 => 2200, _ => 1400 };
        System.Windows.Automation.AutomationProperties.SetName(pause, "Pause before acting");
        sp.Children.Add(pause);

        sp.Children.Add(SubHeader("Speech recognition"));
        var models = new WpfComboBox { Padding = new Thickness(9), Margin = new Thickness(0, 4, 0, 10) };
        var installed = WhisperModelCatalog.All.Where(m => File.Exists(Path.Combine(AppContext.BaseDirectory, "assets", "models", m.FileName))).ToList();
        foreach (var m in installed) models.Items.Add(m == WhisperModelCatalog.BaseEnQ5 ? "Whisper Base · English · faster" : "Whisper Small · English · more accurate, slower");
        models.SelectedIndex = installed.FindIndex(m => m.FileName == _settings.SelectedAsrModel);
        models.SelectionChanged += (_, _) => { if (models.SelectedIndex >= 0) _settings.SelectedAsrModel = installed[models.SelectedIndex].FileName; };
        sp.Children.Add(models);
        var speak = new System.Windows.Controls.CheckBox { Content = "Read short replies aloud in single-request mode", IsChecked = _settings.SpeakReplies, Foreground = _paleMint, Margin = new Thickness(0, 6, 0, 0) };
        speak.Click += (_, _) => _settings.SpeakReplies = speak.IsChecked == true;
        sp.Children.Add(speak);
        return sp;
    }

    private WrapPanel CreateBadgeBar(ModelCapabilityProfile? profile)
    {
        var wrap = new WrapPanel { Margin = new Thickness(0, 6, 0, 8) };
        UpdateBadgeBar(wrap, profile);
        return wrap;
    }

    private static void UpdateBadgeBar(WrapPanel wrap, ModelCapabilityProfile? profile)
    {
        wrap.Children.Clear();
        AddBadge(wrap, "CHAT", profile?.Chat ?? CapabilityStatus.Unknown);
        AddBadge(wrap, "VISION", profile?.Vision ?? CapabilityStatus.Unknown);
        AddBadge(wrap, "TOOLS", profile?.Tools ?? CapabilityStatus.Unknown);
        AddBadge(wrap, "DESKTOP CONTROL", profile?.DesktopControl ?? CapabilityStatus.Unknown);
    }

    private static void AddBadge(WrapPanel wrap, string label, CapabilityStatus status)
    {
        var (bg, fg, tag) = status switch
        {
            CapabilityStatus.VerifiedForRole => (WpfColor.FromRgb(0xDC, 0xF5, 0xEC), WpfColor.FromRgb(0x00, 0x5A, 0x4E), $"{label}: YES"),
            CapabilityStatus.Listed => (WpfColor.FromRgb(218,238,255), WpfColor.FromRgb(21,62,100), $"{label}: SUPPORTED"),
            CapabilityStatus.Unavailable => (WpfColor.FromRgb(0xFD, 0xE7, 0xE4), WpfColor.FromRgb(0x8D, 0x28, 0x1E), $"{label}: NO"),
            _ => (WpfColor.FromRgb(0xEA, 0xEE, 0xF3), WpfColor.FromRgb(0x4B, 0x5B, 0x6E), $"{label}: UNTESTED")
        };
        wrap.Children.Add(new Border
        {
            Background = new SolidColorBrush(bg),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(0, 0, 6, 4),
            Child = new TextBlock { Text = tag, FontSize = 11, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(fg) }
        });
    }

    private UIElement BuildModelsPage()
    {
        var sp = new StackPanel();
        sp.Children.Add(Header("AI Models & Desktop Intelligence"));

        sp.Children.Add(Label("Choose an AI provider to understand natural-language requests and control Windows applications. Kitecue shows when screen information is shared with the selected model."));
        var mode = new WpfComboBox { Padding = new Thickness(8), Margin = new Thickness(0, 8, 0, 4) };
        mode.Items.Add("Local commands only");
        mode.Items.Add("OpenRouter");
        mode.Items.Add("Amazon Bedrock Mantle");
        mode.Items.Add("ChatGPT • subscription");
        mode.SelectedIndex = _settings.LocalOnlyMode ? 0 : _settings.ActivePlannerProvider switch { "openrouter" => 1, "bedrock-mantle" => 2, "chatgpt" => 3, _ => 0 };
        mode.SelectionChanged += (_, _) =>
        {
            _settings.LocalOnlyMode = mode.SelectedIndex == 0;
            _settings.ActivePlannerProvider = mode.SelectedIndex switch { 1 => "openrouter", 2 => "bedrock-mantle", 3 => "chatgpt", _ => "local" };
        };
        sp.Children.Add(mode);

        var chat = BuildChatGptAccount();
        var local = Label("Local-only mode runs basic instant commands (Open Notepad, Open Calculator, List windows) without any AI model. Pick ChatGPT, OpenRouter, or Bedrock Mantle above for full AI desktop control.");
        var router = new StackPanel();
        var bedrock = new StackPanel();
        var pages = new UIElement[] { local, router, bedrock, chat };
        void ShowSelected()
        {
            for (int i = 0; i < pages.Length; i++) pages[i].Visibility = i == mode.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
        }
        mode.SelectionChanged += (_, _) => ShowSelected();
        foreach (var page in pages) sp.Children.Add(page);
        ShowSelected();

        // OpenRouter section
        router.Children.Add(SubHeader("OpenRouter (https://openrouter.ai/api/v1)"));
        var orBadges = CreateBadgeBar(_capResolver.GetCachedProfile(
            ProviderRegistry.OpenRouterId,
            CapabilityStore.ComputeAccountHash(_credentials.ReadSecret("openrouter_api_key")),
            "global", _settings.OpenRouterModelId, "/api/v1/chat/completions"));
        router.Children.Add(orBadges);

        var orStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = _credentials.HasSecret("openrouter_api_key") ? "Key saved (DPAPI)" : "No key configured", Foreground = _paleMint, Margin = new Thickness(0, 0, 0, 4) };
        var orKey = new WpfPasswordBox { Height = 26, Margin = new Thickness(0, 2, 0, 4) };
        var orModel = new WpfTextBox { Text = _settings.OpenRouterModelId, Background = _surface, Foreground = _paleMint, Padding = new Thickness(5), Margin = new Thickness(0, 2, 0, 4) };
        orModel.TextChanged += (_, _) =>
        {
            _settings.OpenRouterModelId = orModel.Text.Trim();
            UpdateBadgeBar(orBadges, _capResolver.GetCachedProfile(
                ProviderRegistry.OpenRouterId,
                CapabilityStore.ComputeAccountHash(_credentials.ReadSecret("openrouter_api_key")),
                "global", _settings.OpenRouterModelId, "/api/v1/chat/completions"));
        };
        var orBtns = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 12) };
        var orSave = Btn("Save OpenRouter Key");
        orSave.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(orKey.Password)) return;
            _credentials.SaveSecret("openrouter_api_key", orKey.Password.Trim());
            orKey.Clear();
            orStatus.Text = "Key saved (DPAPI)";
        };
        var orDel = Btn("Delete Key");
        orDel.Click += (_, _) => { _credentials.DeleteSecret("openrouter_api_key"); orStatus.Text = "Key deleted."; };
        var orTest = Btn("Check Capabilities");
        orTest.Click += async (_, _) =>
        {
            orTest.IsEnabled = false;
            try
            {
                orStatus.Text = "Probing Chat, Multi-turn Tools, and Vision on OpenRouter…";
                using var p = new OpenRouterProvider(_credentials, _capStore, new SystemClock(), usage: _usage);
                var profile = await _capResolver.ProbeAllAsync(p, _settings.OpenRouterModelId, includeVisionProbe: true, CancellationToken.None);
                UpdateBadgeBar(orBadges, profile);
                orStatus.Text = profile.Summary;
            }
            catch (Exception ex) { orStatus.Text = "Could not connect: " + ex.Message; }
            finally { orTest.IsEnabled = true; }
        };
        orBtns.Children.Add(orSave);
        orBtns.Children.Add(orDel);
        orBtns.Children.Add(orTest);
        router.Children.Add(orStatus);
        router.Children.Add(Label("OpenRouter API key"));
        router.Children.Add(orKey);
        router.Children.Add(Label("Model ID:"));
        router.Children.Add(orModel);
        router.Children.Add(orBtns);

        // Bedrock Mantle section
        bedrock.Children.Add(SubHeader("Amazon Bedrock Mantle (bedrock-mantle.{region}.api.aws)"));
        var mBadges = CreateBadgeBar(_capResolver.GetCachedProfile(
            ProviderRegistry.BedrockMantleId,
            CapabilityStore.ComputeAccountHash(_credentials.ReadSecret("bedrock_mantle_api_key"), _settings.MantleRegion),
            _settings.MantleRegion, _settings.MantleModelId,
            string.IsNullOrEmpty(_settings.MantleRouteOverride) ? "/v1/chat/completions" : _settings.MantleRouteOverride));
        bedrock.Children.Add(mBadges);

        var mStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = _credentials.HasSecret("bedrock_mantle_api_key") ? "Key saved (DPAPI)" : "No key configured", Foreground = _paleMint, Margin = new Thickness(0, 0, 0, 4) };
        var mKey = new WpfPasswordBox { Height = 26, Margin = new Thickness(0, 2, 0, 4) };
        var mRegion = new WpfComboBox { Margin = new Thickness(0, 2, 0, 4) };
        foreach (var r in BedrockMantleProvider.SupportedRegions) mRegion.Items.Add(r);
        mRegion.SelectedItem = _settings.MantleRegion;
        mRegion.SelectionChanged += (_, _) => { if (mRegion.SelectedItem is string s) _settings.MantleRegion = s; };
        var mModel = new WpfTextBox { Text = _settings.MantleModelId, Background = _surface, Foreground = _paleMint, Padding = new Thickness(5), Margin = new Thickness(0, 2, 0, 4) };
        mModel.TextChanged += (_, _) => _settings.MantleModelId = mModel.Text.Trim();
        var mRoute = new WpfComboBox { Margin = new Thickness(0, 2, 0, 4) };
        mRoute.Items.Add("(auto-probe)");
        foreach (var rt in BedrockMantleProvider.AllowedInferenceRoutes) mRoute.Items.Add(rt);
        mRoute.SelectedItem = string.IsNullOrEmpty(_settings.MantleRouteOverride) ? "(auto-probe)" : _settings.MantleRouteOverride;
        mRoute.SelectionChanged += (_, _) => { _settings.MantleRouteOverride = mRoute.SelectedItem?.ToString() == "(auto-probe)" ? "" : (mRoute.SelectedItem?.ToString() ?? ""); };

        var mBtns = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 14) };
        var mSave = Btn("Save Mantle Key");
        mSave.Click += (_, _) =>
        {
            var (ok, err) = BedrockMantleProvider.ValidateBedrockBearerKey(mKey.Password);
            if (!ok) { mStatus.Text = err ?? "Invalid key"; return; }
            _credentials.SaveSecret("bedrock_mantle_api_key", mKey.Password.Trim());
            mKey.Clear();
            mStatus.Text = "Key saved (DPAPI)";
        };
        var mDel = Btn("Delete Key");
        mDel.Click += (_, _) => { _credentials.DeleteSecret("bedrock_mantle_api_key"); mStatus.Text = "Key deleted."; };
        var mTest = Btn("Check Capabilities");
        mTest.Click += async (_, _) =>
        {
            mTest.IsEnabled = false;
            try
            {
                mStatus.Text = "Probing Chat, Multi-turn Tools, and Vision on Bedrock Mantle…";
                using var p = new BedrockMantleProvider(_settings.MantleRegion, _credentials, _capStore, new SystemClock(), _usage);
                var profile = await _capResolver.ProbeAllAsync(p, _settings.MantleModelId, includeVisionProbe: true, CancellationToken.None);
                UpdateBadgeBar(mBadges, profile);
                mStatus.Text = profile.Summary;
            }
            catch (Exception ex) { mStatus.Text = "Could not connect: " + ex.Message; }
            finally { mTest.IsEnabled = true; }
        };
        mBtns.Children.Add(mSave);
        mBtns.Children.Add(mDel);
        mBtns.Children.Add(mTest);
        bedrock.Children.Add(mStatus);
        bedrock.Children.Add(Label("Bedrock API key"));
        bedrock.Children.Add(mKey);
        bedrock.Children.Add(Label("AWS Region (Mantle supported list):"));
        bedrock.Children.Add(mRegion);
        bedrock.Children.Add(Label("Model ID:"));
        bedrock.Children.Add(mModel);
        bedrock.Children.Add(Label("Route Override:"));
        bedrock.Children.Add(mRoute);
        bedrock.Children.Add(mBtns);

        return sp;
    }

    private UIElement BuildDiagnosticsPage()
    {
        var sp = new StackPanel();
        sp.Children.Add(Header("Diagnostics & Privacy"));
        var outText = new TextBlock { Text = "Click Run Health Check to inspect microphones, permissions, and saved connections.", Foreground = _paleMint, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 10) };

        var btnHealth = Btn("Run Health Check");
        btnHealth.Click += (_, _) =>
        {
            var mics = WasapiAudioSource.EnumerateCaptureDevices();
            var chat = new ChatGptPlan(_credentials);
            var snap = _usage.GetSnapshot();
            outText.Text =
                $"Kitecue 0.6.1 Health Report (redacted — zero secrets):\n" +
                $"• Microphones: {mics.Count} active\n" +
                $"• Permission mode: {_settings.PermissionMode}\n" +
                $"• Active provider: {(_settings.LocalOnlyMode ? "Local only" : $"{_settings.ActivePlannerProvider} ({_settings.GetActiveModelId()})")}\n" +
                $"• ChatGPT subscription connected: {chat.Connected}\n" +
                $"• OpenRouter key present: {_credentials.HasSecret("openrouter_api_key")}\n" +
                $"• Bedrock Mantle key present: {_credentials.HasSecret("bedrock_mantle_api_key")}\n" +
                $"• Session usage: {snap.RequestCount} requests ({snap.PromptTokens} in / {snap.CompletionTokens} out)\n" +
                $"• Data dir: %LOCALAPPDATA%\\Kitecue";
        };

        var btnWipe = new WpfButton
        {
            Content = "Wipe All Local Kitecue Data",
            Background = _peach,
            Foreground = _ink,
            FontWeight = FontWeights.Bold,
            Padding = new Thickness(12, 6, 12, 6),
            BorderThickness = new Thickness(0),
            Margin = new Thickness(0, 10, 0, 0),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left
        };
        btnWipe.Click += (_, _) =>
        {
            var confirm = System.Windows.MessageBox.Show(
                "Delete all Kitecue local settings, capability cache, and DPAPI-stored API keys?",
                "Confirm Data Wipe", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm == MessageBoxResult.Yes)
            {
                SettingsStore.WipeAllLocalData();
                outText.Text = "All local Kitecue data deleted.";
            }
        };

        sp.Children.Add(btnHealth);
        sp.Children.Add(outText);
        sp.Children.Add(btnWipe);
        return sp;
    }

    private TextBlock Header(string text) => new() { Text = text, FontSize = 21, FontWeight = FontWeights.SemiBold, Foreground = _paleMint, Margin = new Thickness(0, 0, 0, 10) };
    private TextBlock SubHeader(string text) => new() { Text = text, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = _mint, Margin = new Thickness(0, 10, 0, 4) };
    private TextBlock Label(string text) => new() { Foreground = _paleMint, Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 3) };
    private WpfButton Btn(string text) => new() { Content = text, Background = _surface, Foreground = _paleMint, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 0), BorderThickness = new Thickness(0) };
}
