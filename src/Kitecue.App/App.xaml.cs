using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows;
using Kitecue.Audio;
using Kitecue.Core;
using Kitecue.Windows;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace Kitecue.App;

public partial class App : System.Windows.Application
{
    private SingleInstanceGuard? _instanceGuard;
    private WinForms.NotifyIcon? _trayIcon;
    private CompactControlWindow? _controlStrip;
    private OverlayManager? _overlayManager;
    private HotkeyManager? _hotkeys;
    private UiaBroker? _uia;
    private WindowsInputController? _input;
    private WindowsTtsEngine? _tts;
    private TakeoverMonitor? _takeover;
    private AssistantController? _controller;


    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Mode 1: Safe practice target window (separate process for genuine cross-process UIA)
        if (e.Args.Contains("--practice", StringComparer.OrdinalIgnoreCase))
        {
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            var practice = new PracticeWindow();
            MainWindow = practice;
            practice.Show();
            return;
        }

        // Mode 2: CLI automated self-tests
        int stIdx = Array.FindIndex(e.Args, a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase));
        if (stIdx >= 0 && stIdx + 1 < e.Args.Length)
        {
            string mode = e.Args[stIdx + 1].ToLowerInvariant();
            string outDir = Path.GetFullPath(".work/evidence");
            int outIdx = Array.FindIndex(e.Args, a => a.Equals("--out", StringComparison.OrdinalIgnoreCase));
            if (outIdx >= 0 && outIdx + 1 < e.Args.Length) outDir = Path.GetFullPath(e.Args[outIdx + 1]);

            int exitCode;
            try
            {
                string seedArg = "1";
                int sIdx = Array.FindIndex(e.Args, a => a.Equals("--seed", StringComparison.OrdinalIgnoreCase));
                if (sIdx >= 0 && sIdx + 1 < e.Args.Length) seedArg = e.Args[sIdx + 1];

                exitCode = mode switch
                {
                    "drag" => await CheckDragAsync(outDir),
                    "charts" => await CheckChartsAsync(outDir),
                    "timeline" => await CheckTimelineAsync(outDir),
                    "scratch" => await CheckScratchAsync(outDir),
                    "content" => await CheckContentAsync(outDir),
                    "session" => await CheckSessionAsync(outDir),
                    "pauses" => await CheckPausesAsync(outDir),
                    "hands-free" => await CheckContinuousVoiceAsync(outDir),
                    "overlay" => await CheckOverlayAsync(outDir),
                    "agent-e2e" => await DesktopAgentE2eRunner.RunAsync(this, outDir),
                    "slice" => await SliceSelfTestRunner.RunAsync(outDir),
                    "everyday" => await EverydaySelfTestRunner.RunAsync(outDir),
                    "kdenlive-roundtrip" => await KdenliveRoundTripRunner.RunAsync(outDir),
                    "kdenlive" => await KdenliveShortSelfTestRunner.RunAsync(seedArg, outDir),
                    "perf" => await BenchmarksAndVoiceMatrixRunner.RunPerfAsync(outDir),
                    "voice-matrix" => await BenchmarksAndVoiceMatrixRunner.RunVoiceMatrixAsync(outDir),
                    _ => 2
                };
            }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(outDir, "selftest-crash.txt"), ex.ToString());
                exitCode = 99;
            }
            Environment.ExitCode = exitCode;
            Shutdown(exitCode);
            return;
        }

        // Mode 3: Normal single-instance tray assistant
        _instanceGuard = new SingleInstanceGuard();
        if (!_instanceGuard.IsPrimaryInstance)
        {
            var others = Process.GetProcessesByName("Kitecue");
            try
            {
                if (others.Any(proc => proc.Id != Environment.ProcessId &&
                    !string.Equals(proc.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)))
                    System.Windows.MessageBox.Show("A different Kitecue version is open. Save your settings, then right-click its tray icon and choose Quit Kitecue. Open Kitecue 0.6.1 again for AI desktop control.", "Kitecue 0.6.1");
                else _instanceGuard.SignalPrimaryToActivate();
            }
            catch { _instanceGuard.SignalPrimaryToActivate(); }
            finally { foreach(var proc in others) proc.Dispose(); }
            Shutdown(0);
            return;
        }

        StartTrayAssistant();
    }

    private void StartTrayAssistant()
    {
        var clock = new SystemClock();
        _uia = new UiaBroker(clock);
        var capture = new ScreenCaptureService();
        _input = new WindowsInputController { BeforeTypingStep = ct => _voice?.WaitForSpeechAsync(ct) ?? Task.CompletedTask };
        var launcher = new AppDiscoveryLauncher();
        try { _tts = new WindowsTtsEngine(); } catch { _tts = null; }


        _controlStrip = new CompactControlWindow();
        _controlStrip.MarkActiveMonitor();
        _overlayManager = new OverlayManager(() =>
        {
            var b = _controlStrip.GetBoundsPx();
            return b.IsEmpty ? Array.Empty<RectD>() : new[] { b };
        });

        var reducer = new SessionReducer(clock);
        var policy = new AuthorityPolicy();
        var executor = new EffectExecutor(reducer, policy, _uia, _input, _overlayManager, clock, MonitorHelpers.GetMonitors, _tts);
        _controller = new AssistantController(reducer, policy, executor, _uia, capture, launcher, _overlayManager, clock, _tts);
        InitializeDesktopAgent(_uia, capture, _input, launcher, _overlayManager, policy, reducer, clock);

        ConnectTimeline(_controlStrip);
        _controlStrip.ChartButton.Click+=(_,_)=>{
            _controlStrip.Options.Visibility=Visibility.Collapsed;
            PresentChart(_agent?.CurrentChart??ChartSpec.Example("donut"));
        };
        WindowIdentity? keyboardTarget=null;
        _controlStrip.OpeningKeyboard+=async ()=> {
            keyboardTarget=await _uia.GetForegroundWindowAsync(CancellationToken.None);
            if(keyboardTarget?.ProcessId==Environment.ProcessId)keyboardTarget=null;
        };
        _controlStrip.CommandSubmitted += async cmd => {
            var previous=keyboardTarget;
            keyboardTarget=null;
            if(previous!=null && (await _uia.GetForegroundWindowAsync(CancellationToken.None))?.ProcessId==Environment.ProcessId)
            {
                if(!await _uia.FocusWindowAsync(previous,CancellationToken.None))
                {
                    _controlStrip.Display("Check target","Switch back to the app and try again.");
                    return;
                }
                _agentMemory?.RecordActiveWindow(previous);
            }
            Route(cmd,false);
        };
        _controlStrip.TalkRequested += () => StartVoice(false);
        _controlStrip.MuteRequested += MuteVoice;
        _controlStrip.PauseRequested += () => PauseTurn("Paused by user.");
        _controlStrip.ResumeRequested += () => Route("Continue",false);
        _controlStrip.StopRequested += () => StopTurn("Stop button");
        _controlStrip.Closing += (_, e) => { if (!_quitting) { e.Cancel = true; StopTurn("Closed"); _controlStrip.Hide(); } };
        _controlStrip.SettingsRequested += OpenSettings;
        _controlStrip.Show();

        _hotkeys = new HotkeyManager();
        _hotkeys.Attach(_controlStrip);
        _hotkeys.TalkPressed += () => StartVoice(true);
        _hotkeys.TalkReleased += () => _pushRelease?.Cancel();
        if (!_hotkeys.TalkHotkeyRegistered) _controlStrip.SetShortcut("Shortcut busy • use the button");
        _hotkeys.EmergencyStopPressed += () => StopTurn("Emergency shortcut");

        _takeover = new TakeoverMonitor(() => _isAgentActing || _controller?.Executor.IsExecutingEffect == true);
        _takeover.UserTakeoverDetected += reason =>
        {
            _controller?.Executor.TriggerStop($"Takeover: {reason}", AssistantState.Paused);
            Dispatcher.BeginInvoke(() => PauseTurn($"Paused — {reason}"));
        };
        _takeover.InstallOnCurrentUiThread();

        // Disarm actions on workstation lock or suspend
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        _instanceGuard!.ActivationRequested += () =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                _controlStrip?.Expand();
                _controlStrip?.Show();
            });
        };

        SetupTrayIcon();

    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(() =>
        {
            if (_quitting) return;
            _overlayManager?.RebuildMonitors();
            _controlStrip?.MarkActiveMonitor();
        });
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
        {
            _controller?.Policy.RevokeSessionPermissions();
            Dispatcher.BeginInvoke(() => StopTurn("Session locked"));

        }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            _controller?.Policy.RevokeSessionPermissions();
            Dispatcher.BeginInvoke(() => StopTurn("Suspended"));

        }
    }

    private void SetupTrayIcon()
    {
        string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Kitecue.ico");
        Icon icon = File.Exists(icoPath) ? new Icon(icoPath) : SystemIcons.Application;

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Open Kitecue", null, (_, _) => Dispatcher.Invoke(() =>
        {
            _controlStrip?.Expand();
            _controlStrip?.Show();
        }));
        menu.Items.Add("Settings...", null, (_, _) => Dispatcher.Invoke(OpenSettings));
        menu.Items.Add("Open Practice Window", null, (_, _) =>
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
                Process.Start(new ProcessStartInfo(exe, "--practice") { UseShellExecute = false });
        });
        menu.Items.Add("Stop All", null, (_, _) => Dispatcher.Invoke(() =>
            StopTurn("Tray Stop All")));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Quit Kitecue", null, (_, _) => Dispatcher.Invoke(QuitCleanly));

        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = icon,
            Text = "Kitecue Assistant",
            Visible = true,
            ContextMenuStrip = menu
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(() =>
        {
            _controlStrip?.Expand();
            _controlStrip?.Show();
        });
    }

    private bool _quitting;
    private void QuitCleanly()
    {
        _quitting = true;
        StopTurn("Quit");
        _settingsWindow?.Close();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;

        try { _controller?.TriggerEmergencyStop("Quit", disarmMic: true); } catch { }
        _turn?.Cancel();
        try { _takeover?.Dispose(); } catch { }
        try { _hotkeys?.Dispose(); } catch { }
        try { _overlayManager?.Dispose(); } catch { }
        try { _controlStrip?.Close(); } catch { }
        try { _tts?.Dispose(); } catch { }
        try { _uia?.Dispose(); } catch { }
        try { _controller?.DisposeAsync().AsTask().Wait(1500); } catch { }
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        try { _instanceGuard?.Dispose(); } catch { }
        Shutdown(0);
    }
}
