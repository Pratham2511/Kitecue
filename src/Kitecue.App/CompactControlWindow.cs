using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Kitecue.Core;
using Kitecue.Windows;
using WpfColor = System.Windows.Media.Color;

namespace Kitecue.App;

public partial class CompactControlWindow : Window
{
    public event Action? MuteRequested, TalkRequested, StopRequested, PauseRequested, ResumeRequested, SettingsRequested;
    public event Action<string>? CommandSubmitted;
    internal event Action? OpeningKeyboard;
    public event Action<AssistantMode?>? ModeOverrideChanged;

    private bool _live, _muted, _busy, _single;
    private string _micState = "Off";
    private readonly System.Windows.Threading.DispatcherTimer _collapse = new();
    private readonly float[] _amplitudes = new float[7];
    private readonly string _location = System.IO.Path.Combine(SettingsStore.DataDirectory,"overlay-position.txt");
    private string _shortcut = "Ctrl + Alt + Space";
    private int _manualModeCode = -1; // -1 = Auto, 0 = Ask, 1 = Show, 2 = Do (thread-safe via Volatile)
    private TaskCompletionSource<bool>? _confirmTcs;
    private HwndSource? _hwndSource;
    private OverlayGeometrySnapshot _geometrySnapshot = OverlayGeometrySnapshot.Empty;

    internal sealed record OverlayGeometrySnapshot(nint Hwnd, RectD BoundsPx, bool IsVisible, bool IsClosed)
    {
        public static readonly OverlayGeometrySnapshot Empty = new(0, default, false, false);
    }

    internal FloatingReply Replies {get;}
    public CompactControlWindow()
    {
        InitializeComponent();
        Replies=new FloatingReply(this);
        IsVisibleChanged+=(_,_)=>{if(!IsVisible) Replies.Dismiss();};
        Closed+=(_,_)=> Replies.Close();
        Increase.Click+=(_,_)=> Replies.TryCommand("bigger text");
        Decrease.Click+=(_,_)=> Replies.TryCommand("smaller text");
        Dismiss.Click+=(_,_)=> Replies.Dismiss();
        var locations = new System.Windows.Controls.ContextMenu();
        foreach(var place in new[]{"Top left","Top center","Top right","Middle left","Center","Middle right","Bottom left","Bottom center","Bottom right"})
        {
            var item = new System.Windows.Controls.MenuItem {Header=place};
            item.Click+=(_,_)=> Replies.TryCommand("move your text to "+place);
            locations.Items.Add(item);
        }
        Position.Click+=(_,_)=>{locations.PlacementTarget=Position;locations.IsOpen=true;};
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, area.Width);
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Top + 4;

        SourceInitialized += (_, _) =>
        {
            nint hwnd = new WindowInteropHelper(this).Handle;
            _hwndSource = HwndSource.FromHwnd(hwnd);
            _hwndSource?.AddHook(OverlayGeometryWndProc);
            MonitorHelpers.ApplyNonActivatingStyles(hwnd, clickThrough: false);
            MonitorHelpers.ExcludeWindowFromCapture(hwnd);
            RefreshCachedGeometryOnUiThread(hwndOverride: hwnd);
        };

        Loaded += (_, _) => RefreshCachedGeometryOnUiThread();
        LocationChanged += (_, _) => { RefreshCachedGeometryOnUiThread(); Replies.Reposition(); };
        SizeChanged += (_, _) => { RefreshCachedGeometryOnUiThread(); Replies.Reposition(); };
        IsVisibleChanged += (_, _) => RefreshCachedGeometryOnUiThread();
        DpiChanged += (_, _) => RefreshCachedGeometryOnUiThread();
        Closed += (_, _) =>
        {
            _hwndSource?.RemoveHook(OverlayGeometryWndProc);
            _hwndSource = null;
            Volatile.Write(ref _geometrySnapshot, new OverlayGeometrySnapshot(0, default, false, true));
            ResolveConfirmation(false);
        };

        try
        {
            var pos = System.IO.File.ReadAllLines(_location);
            if (pos.Length == 2 && double.TryParse(pos[0], out var x) && double.TryParse(pos[1], out var y) &&
                x >= SystemParameters.VirtualScreenLeft && x + Width <= SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth &&
                y >= SystemParameters.VirtualScreenTop && y + 150 < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight)
            { Left = x; Top = y; }
        }
        catch (System.IO.IOException) { }
        Handle.MouseLeftButtonDown += (_, _) =>
        {
            DragMove();
            try {
                System.IO.Directory.CreateDirectory(SettingsStore.DataDirectory);
                System.IO.File.WriteAllLines(_location,[Left.ToString(),Top.ToString()]);
            } catch (System.IO.IOException) { }
        };
        MoreButton.Click += (_,_) =>
        {
            Options.Visibility = Options.IsVisible ? Visibility.Collapsed : Visibility.Visible;
            if (Options.Visibility == Visibility.Collapsed) HistoryPanel.Visibility = Visibility.Collapsed;
            UpdateModeButtons();
        };
        MuteButton.Click += (_,_) => MuteRequested?.Invoke();
        for (int i = 0; i < _amplitudes.Length; i++)
            Wave.Children.Add(new System.Windows.Controls.Border { Width = 2.5, Height = 3, CornerRadius = new CornerRadius(2),
                Margin = new Thickness(.8,0,.8,0), Background = new SolidColorBrush(WpfColor.FromRgb(113,228,249)) });
        _collapse.Tick += (_,_) =>
        {
            if (Response.IsMouseOver) return;
            _collapse.Stop();
            Response.Visibility = Visibility.Collapsed;
            if (!_busy) Headline.Text = _live ? "Listening" : "Kitecue";
            RefreshButtons();
        };
        Closed += (_,_) => _collapse.Stop();
        TalkButton.Click += (_, _) => TalkRequested?.Invoke();
        StopButton.Click += (_, _) => StopRequested?.Invoke();
        PauseButton.Click += (_, _) => PauseRequested?.Invoke();
        ResumeButton.Click += (_, _) => ResumeRequested?.Invoke();
        SettingsButton.Click += (_, _) => SettingsRequested?.Invoke();
        HideButton.Click += (_, _) => { StopRequested?.Invoke(); Hide(); };
        ExpandButton.Click += (_, _) => Expand(!Entry.IsVisible);
        HistoryButton.Click += (_, _) =>
        {
            HistoryPanel.Visibility = HistoryPanel.IsVisible ? Visibility.Collapsed : Visibility.Visible;
        };
        SendButton.Click += (_, _) => Send();
        Query.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Send(); } };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) StopRequested?.Invoke(); };

        ModeAutoBtn.Click += (_, _) => SetManualMode(null);
        ModeAskBtn.Click += (_, _) => SetManualMode(AssistantMode.Ask);
        ModeShowBtn.Click += (_, _) => SetManualMode(AssistantMode.Show);
        ModeDoBtn.Click += (_, _) => SetManualMode(AssistantMode.Do);

        ConfirmApproveBtn.Click += (_, _) => ResolveConfirmation(true);
        ConfirmDenyBtn.Click += (_, _) => ResolveConfirmation(false);

        Ready();
    }

    public AssistantMode? ManualModeOverride => Volatile.Read(ref _manualModeCode) switch
    {
        0 => AssistantMode.Ask,
        1 => AssistantMode.Show,
        2 => AssistantMode.Do,
        _ => null
    };

    public void SetManualMode(AssistantMode? mode)
    {
        int code = mode switch
        {
            AssistantMode.Ask => 0,
            AssistantMode.Show => 1,
            AssistantMode.Do => 2,
            _ => -1
        };
        Volatile.Write(ref _manualModeCode, code);
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(() => { UpdateModeButtons(); ModeOverrideChanged?.Invoke(mode); });
            return;
        }
        UpdateModeButtons();
        ModeOverrideChanged?.Invoke(mode);
    }

    private void UpdateModeButtons()
    {
        var current = ManualModeOverride;
        var activeBg = new SolidColorBrush(WpfColor.FromRgb(27,101,123));
        var activeFg = System.Windows.Media.Brushes.White;
        var idleBg = new SolidColorBrush(WpfColor.FromRgb(42,48,64));
        var idleFg = new SolidColorBrush(WpfColor.FromRgb(220,232,247));

        void Style(System.Windows.Controls.Button b, bool active)
        {
            b.Background = active ? activeBg : idleBg;
            b.Foreground = active ? activeFg : idleFg;
        }
        Style(ModeAutoBtn, current is null);
        Style(ModeAskBtn, current == AssistantMode.Ask);
        Style(ModeShowBtn, current == AssistantMode.Show);
        Style(ModeDoBtn, current == AssistantMode.Do);
    }

    public void MarkActiveMonitor()
    {
        if (System.Windows.Forms.Screen.AllScreens.Any(screen =>
        {
            var bounds = screen.WorkingArea;
            var scale = VisualTreeHelper.GetDpi(this);
            return bounds.Contains((int)((Left + Width / 2) * scale.DpiScaleX), (int)((Top + 28) * scale.DpiScaleY));
        })) return;
        var area = SystemParameters.WorkArea;
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Top + 4;
    }

    public void Ready()
    {
        SetAgentState(DesktopAgentState.Ready);
        Display("Kitecue", "");
    }

    public void SetShortcut(string label) => Shortcut.Text = _shortcut = label;

    public void Expand(bool open = true)
    {
        Show();
        if(open) OpeningKeyboard?.Invoke();
        Entry.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ExpandButton.ToolTip = open ? "Close typing" : "Type a request";
        nint hwnd = new WindowInteropHelper(this).Handle;
        MonitorHelpers.SetWindowActivating(hwnd, open);
        if (open) { Activate(); Query.Focus(); }
    }

    private void Send()
    {
        if (!SendButton.IsEnabled || string.IsNullOrWhiteSpace(Query.Text)) return;
        string text = Query.Text.Trim();
        Query.Clear();
        nint hwnd = new WindowInteropHelper(this).Handle;
        MonitorHelpers.SetWindowActivating(hwnd, false);
        Expand(false);
        CommandSubmitted?.Invoke(text);
    }

    public void SetTargetWindow(string? title)
    {
        TargetAppText.Text = string.IsNullOrWhiteSpace(title)
            ? "Target: Active window"
            : $"Target: {title}";
    }

    public void SetScreenSharing(bool sharing, string detail)
    {
        ScreenShareBadge.Visibility = sharing ? Visibility.Visible : Visibility.Collapsed;
        ScreenShareBadge.ToolTip = detail;
    }

    public void UpdateHistory(IReadOnlyList<ConversationTurn> turns)
    {
        if (turns.Count == 0)
        {
            HistoryText.Text = "No conversation turns yet.";
            return;
        }
        var sb = new StringBuilder();
        foreach (var t in turns.TakeLast(10))
        {
            string who = t.Role == "user" ? "You" : "Kitecue";
            sb.AppendLine($"{who}: {t.Text}");
        }
        HistoryText.Text = sb.ToString().TrimEnd();
    }

    public void SetAgentState(DesktopAgentState state, bool hasPausedTask = false)
    {
        Headline.Foreground = state switch
        {
            DesktopAgentState.Error => new SolidColorBrush(WpfColor.FromRgb(255,164,163)),
            DesktopAgentState.Paused or DesktopAgentState.WaitingForUser => new SolidColorBrush(WpfColor.FromRgb(255,218,163)),
            _ => System.Windows.Media.Brushes.White
        };
        bool activeRun = state is DesktopAgentState.Thinking or DesktopAgentState.LookingAtScreen or DesktopAgentState.Working or DesktopAgentState.Verifying;
        PauseButton.Visibility = activeRun ? Visibility.Visible : Visibility.Collapsed;
        ResumeButton.Visibility = (state == DesktopAgentState.Paused || hasPausedTask) && !activeRun ? Visibility.Visible : Visibility.Collapsed;
    }

    public Task<bool> PromptConfirmationAsync(ConfirmationRequest req, CancellationToken ct)
    {
        if (Volatile.Read(ref _geometrySnapshot).IsClosed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return Task.FromResult(false);

        if (!Dispatcher.CheckAccess())
        {
            return Dispatcher.InvokeAsync(() => PromptConfirmationAsync(req, ct)).Task.Unwrap();
        }

        // Cancel any previous pending confirmation cleanly
        _confirmTcs?.TrySetResult(false);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _confirmTcs = tcs;
        ConfirmText.Text = req.TargetSummary + " · " + req.Reason;
        ConfirmBar.Visibility = Visibility.Visible;
        SetAgentState(DesktopAgentState.WaitingForUser);
        RefreshCachedGeometryOnUiThread();
        ct.Register(() =>
        {
            if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                Dispatcher.BeginInvoke(() => { if (ReferenceEquals(_confirmTcs,tcs)) ResolveConfirmation(false); });
            else
                tcs.TrySetResult(false);
        });
        return tcs.Task;
    }

    public void ResolveConfirmation(bool approved)
    {
        var tcs = Interlocked.Exchange(ref _confirmTcs, null);
        tcs?.TrySetResult(approved);
        if (Dispatcher.CheckAccess() && !Volatile.Read(ref _geometrySnapshot).IsClosed)
        {
            ConfirmBar.Visibility = Visibility.Collapsed;
            RefreshCachedGeometryOnUiThread();
        }
        else if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!Volatile.Read(ref _geometrySnapshot).IsClosed)
                {
                    ConfirmBar.Visibility = Visibility.Collapsed;
                    RefreshCachedGeometryOnUiThread();
                }
            });
        }
    }

    public void Display(string title, string reply, string? heard = null, bool busy = false, bool listening = false, bool hasPausedTask = false)
    {
        _collapse.Stop();
        _busy = busy;
        _single = listening;
        Headline.Text = title;
        Reply.Text = reply;
        Heard.Text = heard;
        Heard.Visibility = string.IsNullOrEmpty(heard) ? Visibility.Collapsed : Visibility.Visible;
        Response.Visibility = Visibility.Collapsed;
        Replies.Present(reply,heard,busy||hasPausedTask);

        if (!busy && !hasPausedTask && !string.IsNullOrEmpty(reply))
        {
            _collapse.Interval = TimeSpan.FromSeconds(Math.Clamp(5 + reply.Length / 15,7,60));
            _collapse.Start();
        }
        if (!busy) PauseButton.Visibility = Visibility.Collapsed;
        ResumeButton.Visibility = !busy && hasPausedTask ? Visibility.Visible : Visibility.Collapsed;
        RefreshButtons();

        var settings = SettingsStore.Load();
        string providerLabel = settings.LocalOnlyMode ? "Local" : settings.ActivePlannerProvider switch
        {
            "openrouter" => $"OpenRouter · {ShortModel(settings.OpenRouterModelId)}",
            "bedrock-mantle" => $"Mantle · {ShortModel(settings.MantleModelId)}",
            "chatgpt" => $"ChatGPT · {ShortModel(settings.ChatGptModelId)}",
            _ => "Local"
        };
        Mode.Text = "Kitecue   /   " + providerLabel;
        TalkButton.Content = settings.ListeningMode == "ContinuousEchoGated" ? "Start session" : "Speak";
    }

    public void SetSession(bool live,bool muted,string status)
    {
        bool opening = live && !_live;
        _live = live;
        _muted = muted;
        _micState = status;
        if (!_busy && !ResumeButton.IsVisible && (opening || !Replies.IsVisible || Headline.Text is "Listening" or "Starting" or "Hearing you" or "Transcribing"))
            Headline.Text = live ? status : muted ? "Muted" : "Kitecue";
        if (opening && !_busy && !ResumeButton.IsVisible) { _collapse.Stop(); Response.Visibility = Visibility.Collapsed; }
        if (!live || opening)
        {
            Array.Clear(_amplitudes);
            Level(-96);
        }
        RefreshButtons();
    }

    private void RefreshButtons()
    {
        bool ongoing = _live || _muted;
        TalkButton.Visibility = _busy || ongoing ? Visibility.Collapsed : Visibility.Visible;
        StopButton.Visibility = _busy || ongoing ? Visibility.Visible : Visibility.Collapsed;
        MuteButton.Visibility = ongoing ? Visibility.Visible : Visibility.Collapsed;
        MuteButton.Content = _muted ? "\uE74F" : "\uE720";
        MuteButton.ToolTip = _muted ? "Unmute microphone" : "Mute microphone";
        System.Windows.Automation.AutomationProperties.SetName(MuteButton,MuteButton.ToolTip.ToString());
        Wave.Visibility = Meter.Visibility = _live || _single ? Visibility.Visible : Visibility.Collapsed;
        Mark.Visibility = Wave.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        Shortcut.Text = _live ? (Headline.Text == _micState ? "Mic on  ·  Hands-free" : "Mic on  ·  " + _micState) :
            _muted ? "Mic muted" : _single ? "Mic on" : _busy ? "Mic off" : _shortcut;
        Shortcut.Foreground = _live || _single ? new SolidColorBrush(WpfColor.FromRgb(123,219,239)) : new SolidColorBrush(WpfColor.FromRgb(170,185,209));
    }

    public void Caption(string text)
    {
        Heard.Text = text;
        Replies.Present(text);
        Heard.Visibility = Visibility.Visible;
    }
    public void Progress(string detail)
    {
        Reply.Text = detail;
        Replies.Present(detail,Heard.Text,true);
    }

    private static string ShortModel(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "no model";
        int slash = id.LastIndexOf('/');
        string s = slash >= 0 ? id[(slash + 1)..] : id;
        return s.Length > 24 ? s[..24] + "…" : s;
    }

    public void Level(double db)
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(() => Level(db));
            return;
        }
        Meter.Value = Math.Clamp((db + 65) * 1.7, 0, 100);
        Array.Copy(_amplitudes,1,_amplitudes,0,_amplitudes.Length-1);
        _amplitudes[^1] = (float)Meter.Value;
        for (int i=0;i<_amplitudes.Length;i++)
        {
            var bar=(FrameworkElement)Wave.Children[i];
            bar.Height = 3 + _amplitudes[i] * (.235 - .04 * Math.Abs(i-3));
        }
    }

    private nint OverlayGeometryWndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        // WM_MOVE (0x0003), WM_SIZE (0x0005), WM_SHOWWINDOW (0x0018), WM_WINDOWPOSCHANGED (0x0047), WM_DPICHANGED (0x02E0), WM_DISPLAYCHANGE (0x007E)
        if (msg is 0x0003 or 0x0005 or 0x0018 or 0x0047 or 0x02E0 or 0x007E)
        {
            RefreshCachedGeometryOnUiThread(hwndOverride: hwnd);
        }
        return nint.Zero;
    }

    private void RefreshCachedGeometryOnUiThread(nint hwndOverride = 0)
    {
        if (!Dispatcher.CheckAccess()) return;
        var prev = Volatile.Read(ref _geometrySnapshot);
        if (prev.IsClosed) return;

        nint hwnd = hwndOverride != 0 ? hwndOverride : (prev.Hwnd != 0 ? prev.Hwnd : new WindowInteropHelper(this).Handle);
        bool visible = IsVisible && hwnd != 0;
        RectD bounds = visible ? MonitorHelpers.GetWindowBoundsPx(hwnd) : default;
        if (visible && bounds.IsEmpty && ActualWidth > 0 && ActualHeight > 0)
        {
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
            bounds = new RectD(Left * dpi.DpiScaleX, Top * dpi.DpiScaleY, ActualWidth * dpi.DpiScaleX, ActualHeight * dpi.DpiScaleY);
        }
        Volatile.Write(ref _geometrySnapshot, new OverlayGeometrySnapshot(hwnd, bounds, visible, IsClosed: false));
    }

    /// <summary>
    /// Thread-safe lock-free physical pixel bounds accessor callable from any background thread
    /// (screen capture masking, click occlusion guard, observation pipeline) without touching WPF Dispatcher.
    /// </summary>
    public RectD GetBoundsPx()
    {
        var snap = Volatile.Read(ref _geometrySnapshot);
        if (snap.IsClosed || !snap.IsVisible || snap.Hwnd == 0)
            return default;

        var live = MonitorHelpers.GetWindowBoundsPx(snap.Hwnd);
        return !live.IsEmpty ? live : snap.BoundsPx;
    }
}
