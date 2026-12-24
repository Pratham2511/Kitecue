using System.Collections.Concurrent;
using System.Diagnostics;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Patterns;
using FlaUI.UIA3;
using Kitecue.Core;

namespace Kitecue.Windows;

/// <summary>
/// Isolated UI Automation broker running all FlaUI.UIA3 calls on a dedicated COM MTA thread
/// with per-call timeouts, bounded element/depth traversal, automatic restart on hung providers,
/// and password/private field redaction.
/// </summary>
public sealed class UiaBroker : IUiaBroker
{
    private readonly IClock _clock;
    private readonly TimeSpan _callTimeout;
    private readonly int _maxElements;
    private readonly int _maxDepth;
    private readonly object _workerLock = new();

    private BlockingCollection<Action<UIA3Automation>>? _workQueue;
    private Thread? _mtaThread;
    private bool _disposed;

    public UiaBroker(IClock clock, TimeSpan? callTimeout = null, int maxElements = 450, int maxDepth = 12)
    {
        _clock = clock;
        _callTimeout = callTimeout ?? TimeSpan.FromSeconds(4);
        _maxElements = maxElements;
        _maxDepth = maxDepth;
        StartWorker();
    }

    private void StartWorker()
    {
        lock (_workerLock)
        {
            if (_disposed || _workQueue is not null) return;
            var q = new BlockingCollection<Action<UIA3Automation>>(boundedCapacity: 32);
            _workQueue = q;
            _mtaThread = new Thread(() =>
            {
                using var automation = new UIA3Automation();
                foreach (var item in q.GetConsumingEnumerable())
                {
                    try { item(automation); }
                    catch { /* caller gets exception via TCS */ }
                }
            })
            {
                IsBackground = true,
                Name = "Kitecue.UIA3.MTA"
            };
            _mtaThread.SetApartmentState(ApartmentState.MTA);
            _mtaThread.Start();
        }
    }

    private void RestartWorker(BlockingCollection<Action<UIA3Automation>>? expired)
    {
        lock (_workerLock)
        {
            if (!ReferenceEquals(expired, _workQueue)) return;
            try { _workQueue?.CompleteAdding(); } catch { }
            _workQueue = null;
            _mtaThread = null;
        }
        StartWorker();
    }

    private async Task<T> RunOnMtaAsync<T>(Func<UIA3Automation, CancellationToken, T> work, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        BlockingCollection<Action<UIA3Automation>>? q;
        lock (_workerLock) q = _workQueue;
        if (q is null || q.IsAddingCompleted)
        {
            StartWorker();
            lock (_workerLock) q = _workQueue;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_callTimeout);
        var deadline = timeoutCts.Token;
        bool accepted;
        try
        {
            accepted = q is not null && q.TryAdd(auto =>
            {
                if (deadline.IsCancellationRequested || _disposed || !ReferenceEquals(q,Volatile.Read(ref _workQueue)))
                {
                    if (deadline.IsCancellationRequested) tcs.TrySetCanceled(deadline);
                    else tcs.TrySetException(new TimeoutException("Retired UI Automation worker."));
                    return;
                }
                try { tcs.TrySetResult(work(auto, deadline)); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            }, 0, ct);
        }
        catch (InvalidOperationException) { accepted = false; }
        if (!accepted) throw new TimeoutException("UI Automation is busy.");
        try
        {
            return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // UIA provider hung: spin up a fresh MTA worker so future calls stay responsive
            RestartWorker(q);
            throw new TimeoutException($"UIA operation timed out after {_callTimeout.TotalMilliseconds:0} ms; restarted MTA worker.");
        }
    }

    public Task<WindowIdentity?> GetForegroundWindowAsync(CancellationToken cancellationToken)
    {
        if (Win32Native.IsSecureDesktopOrLocked()) return Task.FromResult<WindowIdentity?>(null);
        nint hwnd = Win32Native.GetForegroundWindow();
        if (hwnd == 0) return Task.FromResult<WindowIdentity?>(null);
        return Task.FromResult(BuildWindowIdentity(hwnd, isForeground: true));
    }

    public Task<IReadOnlyList<WindowIdentity>> ListTopLevelWindowsAsync(CancellationToken cancellationToken)
    {
        var results = new List<WindowIdentity>();
        if (Win32Native.IsSecureDesktopOrLocked()) return Task.FromResult<IReadOnlyList<WindowIdentity>>(results);

        nint fg = Win32Native.GetForegroundWindow();
        Win32Native.EnumWindows((hwnd, _) =>
        {
            if (!Win32Native.IsWindowVisible(hwnd)) return true;
            string title = Win32Native.GetTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title)) return true;
            var id = BuildWindowIdentity(hwnd, hwnd == fg);
            if (id is not null && !id.BoundsPx.IsEmpty) results.Add(id);
            return true;
        }, 0);

        return Task.FromResult<IReadOnlyList<WindowIdentity>>(results);
    }

    public Task<UiObservation?> ObserveWindowAsync(WindowIdentity window, long observationId, CancellationToken cancellationToken)
    {
        return RunOnMtaAsync<UiObservation?>((auto, deadline) =>
        {
            if (Win32Native.IsSecureDesktopOrLocked()) return null;
            var timer = Stopwatch.StartNew();
            var budgetMs = Math.Min(1350, _callTimeout.TotalMilliseconds * 0.65);
            var root = auto.FromHandle(window.Hwnd);
            if (root is null) return null;

            var refreshedWin = BuildWindowIdentity(window.Hwnd, Win32Native.GetForegroundWindow() == window.Hwnd) ?? window;
            var elements = new List<UiElementInfo>();
            bool hasModal = false;
            string? modalTitle = null;
            int seq = 0;

            var queue = new Queue<(AutomationElement El, int Depth)>();
            queue.Enqueue((root, 0));

            while (queue.Count > 0 && elements.Count < _maxElements)
            {
                deadline.ThrowIfCancellationRequested();
                // A large accessibility tree need not block the planner or cost a worker restart.
                if (timer.Elapsed.TotalMilliseconds >= budgetMs) break;
                var (el, depth) = queue.Dequeue();
                if (depth > _maxDepth) continue;

                try
                {
                    var ct = el.Properties.ControlType.ValueOrDefault;
                    string name = el.Properties.Name.ValueOrDefault ?? string.Empty;
                    string autoId = el.Properties.AutomationId.ValueOrDefault ?? string.Empty;
                    bool isPassword = el.Properties.IsPassword.ValueOrDefault;
                    bool isEnabled = el.Properties.IsEnabled.ValueOrDefault;
                    bool isOffscreen = el.Properties.IsOffscreen.ValueOrDefault;
                    var rect = el.Properties.BoundingRectangle.ValueOrDefault;

                    // Detect modal child window/dialog
                    if (depth > 0 && ct == ControlType.Window)
                    {
                        bool modal = false;
                        try { modal = el.Patterns.Window.PatternOrDefault?.IsModal.ValueOrDefault ?? false; } catch { }
                        if (modal || name.Contains("Dialog", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("Modal", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("Error", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("Missing", StringComparison.OrdinalIgnoreCase))
                        {
                            hasModal = true;
                            modalTitle ??= string.IsNullOrWhiteSpace(name) ? "Modal Dialog" : name;
                        }
                    }

                    bool isPrivate = isPassword ||
                                     autoId.Contains("Password", StringComparison.OrdinalIgnoreCase) ||
                                     name.Contains("Password", StringComparison.OrdinalIgnoreCase);

                    if (depth > 0)
                    {
                        var patterns = new List<string>();
                        string? value = null;

                        if (el.Patterns.Invoke.IsSupported) patterns.Add("Invoke");
                        if (el.Patterns.Toggle.IsSupported) patterns.Add("Toggle");
                        if (el.Patterns.SelectionItem.IsSupported) patterns.Add("SelectionItem");
                        double? sy = null, sx = null;
                        if (el.Patterns.Scroll.IsSupported)
                        {
                            patterns.Add("Scroll");
                            try {
                                var scroll=el.Patterns.Scroll.Pattern;
                                if(scroll.VerticallyScrollable.ValueOrDefault) sy=scroll.VerticalScrollPercent.ValueOrDefault;
                                if(scroll.HorizontallyScrollable.ValueOrDefault) sx=scroll.HorizontalScrollPercent.ValueOrDefault;
                            } catch (Exception) { /* UIA providers can omit optional percent properties. */ }
                        }
                        if (el.Patterns.ExpandCollapse.IsSupported) patterns.Add("ExpandCollapse");
                        if (el.Patterns.Value.IsSupported)
                        {
                            patterns.Add("Value");
                            if (!isPrivate)
                            {
                                try { value = el.Patterns.Value.Pattern.Value.ValueOrDefault; } catch { }
                            }
                        }
                        if (string.IsNullOrEmpty(value) && !isPrivate && el.Patterns.Text.IsSupported &&
                            (ct == ControlType.Document || ct == ControlType.Edit))
                        {
                            patterns.Add("Text");
                            try { value = el.Patterns.Text.Pattern.DocumentRange.GetText(2400); } catch { }
                        }
                        if (el.Patterns.Toggle.IsSupported && !isPrivate && string.IsNullOrEmpty(value))
                        {
                            try { value = $"Toggle={el.Patterns.Toggle.Pattern.ToggleState.ValueOrDefault}"; } catch { }
                        }
                        if (el.Patterns.SelectionItem.IsSupported && !isPrivate && string.IsNullOrEmpty(value))
                        {
                            try
                            {
                                if (el.Patterns.SelectionItem.Pattern.IsSelected.ValueOrDefault)
                                    value = "Selected";
                            }
                            catch { }
                        }

                        var bounds = new RectD(rect.X, rect.Y, Math.Max(0, rect.Width), Math.Max(0, rect.Height));
                        if (!string.IsNullOrWhiteSpace(name) || !string.IsNullOrWhiteSpace(autoId) || patterns.Count > 0)
                        {
                            elements.Add(new UiElementInfo(
                                ElementId: $"e{++seq}",
                                ControlType: ct.ToString(),
                                Name: isPrivate ? (string.IsNullOrWhiteSpace(name) ? "Password" : name) : name,
                                AutomationId: autoId,
                                BoundsPx: bounds,
                                IsEnabled: isEnabled,
                                IsOffscreen: isOffscreen,
                                IsPassword: isPassword,
                                IsPrivate: isPrivate,
                                Value: isPrivate ? null : value,
                                SupportedPatterns: patterns,
                                Depth: depth, ScrollY: sy, ScrollX: sx));
                        }
                    }

                    if (depth < _maxDepth)
                    {
                        var children = el.FindAllChildren();
                        foreach (var child in children)
                        {
                            if (elements.Count + queue.Count >= _maxElements * 2) break;
                            queue.Enqueue((child, depth + 1));
                        }
                    }
                }
                catch
                {
                    // Skip transiently disappeared UIA element
                }
            }

            return new UiObservation(
                observationId,
                _clock.UtcNow,
                _clock.MonotonicNow,
                refreshedWin with { ActiveModalTitle = modalTitle },
                elements,
                hasModal,
                modalTitle) { Partial = queue.Count != 0 };
        }, cancellationToken);
    }

    public Task<bool> InvokeAsync(WindowIdentity window, UiElementInfo target, CancellationToken cancellationToken)
    {
        return RunOnMtaAsync((auto, deadline) =>
        {
            var el = FindLiveElement(auto, window, target);
            deadline.ThrowIfCancellationRequested();
            if (el is null) return false;
            if (el.Properties.IsPassword.ValueOrDefault) return false;

            if (el.Patterns.Invoke.IsSupported)
            {
                deadline.ThrowIfCancellationRequested();
                el.Patterns.Invoke.Pattern.Invoke();
                return true;
            }
            if (el.Patterns.Toggle.IsSupported)
            {
                deadline.ThrowIfCancellationRequested();
                el.Patterns.Toggle.Pattern.Toggle();
                return true;
            }
            if (el.Patterns.SelectionItem.IsSupported)
            {
                deadline.ThrowIfCancellationRequested();
                el.Patterns.SelectionItem.Pattern.Select();
                return true;
            }
            return false;
        }, cancellationToken);
    }

    public Task<bool> FocusElementAsync(WindowIdentity window, UiElementInfo target, CancellationToken ct)
        => RunOnMtaAsync((auto, deadline) =>
        {
            if (Win32Native.GetForegroundWindow() != window.Hwnd || Win32Native.IsSecureDesktopOrLocked()) return false;
            var el = FindLiveElement(auto, window, target);
            deadline.ThrowIfCancellationRequested();
            if (el is null || el.Properties.IsPassword.ValueOrDefault || !el.Properties.IsEnabled.ValueOrDefault)
                return false;
            try
            {
                el.Focus();
                return true;
            }
            catch
            {
                return false;
            }
        }, ct);

    private static bool IsEditableUiaElement(AutomationElement el)
    {
        var ct = el.Properties.ControlType.ValueOrDefault;
        if (ct is ControlType.Edit or ControlType.Document) return true;
        if (ct is ControlType.Group or ControlType.Custom)
        {
            if (el.Patterns.Text.IsSupported || el.Patterns.Value.IsSupported) return true;
            if (el.Properties.IsKeyboardFocusable.ValueOrDefault) return true;
        }
        return false;
    }

    private static bool IsSameOrDescendant(UIA3Automation auto, AutomationElement container, AutomationElement focused)
    {
        try
        {
            if (focused.Equals(container)) return true;
            var walker = auto.TreeWalkerFactory.GetControlViewWalker();
            var cur = focused;
            for (int depth = 0; depth < 8 && cur is not null; depth++)
            {
                cur = walker.GetParent(cur);
                if (cur is not null && cur.Equals(container)) return true;
            }
            var cRect = container.Properties.BoundingRectangle.ValueOrDefault;
            var fRect = focused.Properties.BoundingRectangle.ValueOrDefault;
            if (!cRect.IsEmpty && !fRect.IsEmpty &&
                fRect.Width > 0 && fRect.Height > 0 &&
                cRect.Contains((int)(fRect.X + fRect.Width / 2.0), (int)(fRect.Y + fRect.Height / 2.0)))
            {
                return true;
            }
        }
        catch { }
        return false;
    }

    public Task<bool> HasEditableFocusAsync(WindowIdentity window, UiElementInfo target, CancellationToken ct)
        => RunOnMtaAsync((auto, deadline) =>
        {
            if (Win32Native.GetForegroundWindow() != window.Hwnd || Win32Native.IsSecureDesktopOrLocked()) return false;
            var el = FindLiveElement(auto, window, target);
            deadline.ThrowIfCancellationRequested();
            if (el is null || el.Properties.IsPassword.ValueOrDefault || !el.Properties.IsEnabled.ValueOrDefault)
                return false;
            if (!IsEditableUiaElement(el)) return false;
            if (el.Patterns.Value.IsSupported && el.Patterns.Value.Pattern.IsReadOnly.ValueOrDefault)
                return false;

            if (el.Properties.HasKeyboardFocus.ValueOrDefault)
                return true;

            // In browser contenteditable composers (ChatGPT, WhatsApp Web, Slack, Gmail, etc.),
            // keyboard focus often lands on an inner <p>/<span>/Text/Group descendant of the composer box.
            try
            {
                var focused = auto.FocusedElement();
                if (focused is not null &&
                    !focused.Properties.IsPassword.ValueOrDefault &&
                    focused.Properties.ProcessId.ValueOrDefault == window.ProcessId &&
                    IsSameOrDescendant(auto, el, focused))
                {
                    return true;
                }
            }
            catch { }

            return false;
        }, ct);

    public Task<bool> SetValueAsync(WindowIdentity window, UiElementInfo target, string value, CancellationToken cancellationToken)
    {
        return RunOnMtaAsync((auto, deadline) =>
        {
            var el = FindLiveElement(auto, window, target);
            deadline.ThrowIfCancellationRequested();
            if (el is null) return false;
            if (el.Properties.IsPassword.ValueOrDefault) return false;

            if (el.Patterns.Value.IsSupported)
            {
                var vp = el.Patterns.Value.Pattern;
                if (vp.IsReadOnly.ValueOrDefault) return false;
                if (!el.Properties.HasKeyboardFocus.ValueOrDefault || Win32Native.GetForegroundWindow() != window.Hwnd) return false;
                deadline.ThrowIfCancellationRequested();
                vp.SetValue(value);
                return true;
            }
            return false;
        }, cancellationToken);
    }

    public Task<bool> ToggleAsync(WindowIdentity window, UiElementInfo target, CancellationToken cancellationToken)
    {
        return RunOnMtaAsync((auto, deadline) =>
        {
            var el = FindLiveElement(auto, window, target);
            deadline.ThrowIfCancellationRequested();
            if (el is null || !el.Patterns.Toggle.IsSupported) return false;
            deadline.ThrowIfCancellationRequested();
            el.Patterns.Toggle.Pattern.Toggle();
            return true;
        }, cancellationToken);
    }

    public Task<bool> SelectAsync(WindowIdentity window, UiElementInfo target, CancellationToken cancellationToken)
    {
        return RunOnMtaAsync((auto, deadline) =>
        {
            var el = FindLiveElement(auto, window, target);
            deadline.ThrowIfCancellationRequested();
            if (el is null || !el.Patterns.SelectionItem.IsSupported) return false;
            deadline.ThrowIfCancellationRequested();
            el.Patterns.SelectionItem.Pattern.Select();
            return true;
        }, cancellationToken);
    }

    public Task<bool> ScrollAsync(WindowIdentity window, UiElementInfo target, int verticalAmount, CancellationToken cancellationToken)
    {
        return RunOnMtaAsync((auto, deadline) =>
        {
            var el = FindLiveElement(auto, window, target);
            deadline.ThrowIfCancellationRequested();
            if (el is null || !el.Patterns.Scroll.IsSupported) return false;
            var sp = el.Patterns.Scroll.Pattern;
            if (!sp.VerticallyScrollable.ValueOrDefault) return false;
            int count = Math.Clamp(Math.Abs(verticalAmount), 1, 10);
            for (int step = 0; step < count; step++)
            {
                deadline.ThrowIfCancellationRequested();
                if (Win32Native.GetForegroundWindow()!=window.Hwnd) return step != 0;
                var y = sp.VerticalScrollPercent.ValueOrDefault;
                if ((verticalAmount > 0 && y >= 100) || (verticalAmount < 0 && y == 0)) return step != 0;
                deadline.ThrowIfCancellationRequested();
                sp.Scroll(ScrollAmount.NoAmount, verticalAmount >= 0 ? ScrollAmount.SmallIncrement : ScrollAmount.SmallDecrement);
            }
            return true;
        }, cancellationToken);
    }

    public Task<string?> ReadElementValueOrNameAsync(WindowIdentity window, string automationIdOrName, CancellationToken cancellationToken)
    {
        return RunOnMtaAsync<string?>((auto, deadline) =>
        {
            var root = auto.FromHandle(window.Hwnd);
            if (root is null) return null;

            var cf = auto.ConditionFactory;
            var el = root.FindFirstDescendant(cf.ByAutomationId(automationIdOrName))
                     ?? root.FindFirstDescendant(cf.ByName(automationIdOrName));
            if (el is null) return null;
            if (el.Properties.IsPassword.ValueOrDefault) return null;

            if (el.Patterns.Value.IsSupported)
            {
                try
                {
                    var v = el.Patterns.Value.Pattern.Value.ValueOrDefault;
                    if (v is not null) return v;
                }
                catch { }
            }

            if (el.Patterns.Text.IsSupported)
            {
                try
                {
                    var t = el.Patterns.Text.Pattern.DocumentRange.GetText(4096);
                    if (!string.IsNullOrEmpty(t)) return t;
                }
                catch { }
            }

            return el.Properties.Name.ValueOrDefault;
        }, cancellationToken);
    }

    public Task<bool> FocusWindowAsync(WindowIdentity window, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool ok = MonitorHelpers.TryFocusWindow(window.Hwnd);
        return Task.FromResult(ok);
    }

    public Task<bool> HitTestPointBelongsToWindowAsync(PointD screenPx, WindowIdentity window, CancellationToken cancellationToken)
    {
        var pt = new Win32Native.POINT { X = (int)Math.Round(screenPx.X), Y = (int)Math.Round(screenPx.Y) };
        nint hit = Win32Native.WindowFromPoint(pt);
        if (hit == 0) return Task.FromResult(false);
        nint root = Win32Native.GetAncestor(hit, Win32Native.GA_ROOT);
        return Task.FromResult(hit == window.Hwnd || root == window.Hwnd);
    }

    public Task<bool> MinimizeWindowAsync(WindowIdentity window, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (window.Hwnd == 0 || !Win32Native.IsWindow(window.Hwnd) ||
            BuildWindowIdentity(window.Hwnd,false)?.MatchesSameWindow(window) != true) return Task.FromResult(false);
        Win32Native.ShowWindow(window.Hwnd, Win32Native.SW_MINIMIZE);
        return Task.FromResult(true);
    }

    public Task<bool> MaximizeWindowAsync(WindowIdentity window, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (window.Hwnd == 0 || !Win32Native.IsWindow(window.Hwnd) ||
            BuildWindowIdentity(window.Hwnd,false)?.MatchesSameWindow(window) != true) return Task.FromResult(false);
        Win32Native.ShowWindow(window.Hwnd, Win32Native.SW_MAXIMIZE);
        return Task.FromResult(true);
    }

    public Task<bool> RestoreWindowAsync(WindowIdentity window, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (window.Hwnd == 0 || !Win32Native.IsWindow(window.Hwnd) ||
            BuildWindowIdentity(window.Hwnd,false)?.MatchesSameWindow(window) != true) return Task.FromResult(false);
        Win32Native.ShowWindow(window.Hwnd, Win32Native.SW_RESTORE);
        return Task.FromResult(true);
    }

    public Task<bool> CloseWindowAsync(WindowIdentity window, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (window.Hwnd == 0 || !Win32Native.IsWindow(window.Hwnd) ||
            BuildWindowIdentity(window.Hwnd,false)?.MatchesSameWindow(window) != true) return Task.FromResult(false);
        return Task.FromResult(Win32Native.PostMessage(window.Hwnd, Win32Native.WM_CLOSE, 0, 0));
    }

    public Task<bool> SelectTextAsync(WindowIdentity window, UiElementInfo target, int startIndex, int length, CancellationToken cancellationToken)
    {
        return RunOnMtaAsync((auto, deadline) =>
        {
            var el = FindLiveElement(auto, window, target);
            deadline.ThrowIfCancellationRequested();
            if (el is null || el.Properties.IsPassword.ValueOrDefault) return false;
            if (!el.Patterns.Text.IsSupported) return false;
            var range = el.Patterns.Text.Pattern.DocumentRange.Clone();
            if (startIndex > 0) range.Move(TextUnit.Character, startIndex);
            if (length > 0)
            {
                var end = range.Clone();
                end.Move(TextUnit.Character, length);
                range.MoveEndpointByRange(TextPatternRangeEndpoint.End, end, TextPatternRangeEndpoint.Start);
            }
            deadline.ThrowIfCancellationRequested();
            range.Select();
            return true;
        }, cancellationToken);
    }

    public Task<string?> ReadDocumentTextAsync(WindowIdentity window, UiElementInfo? target, CancellationToken cancellationToken)
    {
        return RunOnMtaAsync<string?>((auto, deadline) =>
        {
            var root = auto.FromHandle(window.Hwnd);
            if (root is null) return null;

            AutomationElement? el = target is not null ? FindLiveElement(auto, window, target) : null;
            if (el is null && target is null)
            {
                var cf = auto.ConditionFactory;
                el = root.FindFirstDescendant(cf.ByControlType(ControlType.Document))
                     ?? root.FindFirstDescendant(cf.ByControlType(ControlType.Edit));
            }
            if (el is null || el.Properties.IsPassword.ValueOrDefault) return null;

            if (el.Patterns.Text.IsSupported)
            {
                try
                {
                    string txt = el.Patterns.Text.Pattern.DocumentRange.GetText(16384);
                    if (!string.IsNullOrEmpty(txt)) return txt;
                }
                catch { }
            }
            if (el.Patterns.Value.IsSupported)
            {
                try
                {
                    string? val = el.Patterns.Value.Pattern.Value.ValueOrDefault;
                    if (!string.IsNullOrEmpty(val)) return val;
                }
                catch { }
            }
            // Web contenteditable boxes often store typed text in child Text/Edit nodes rather than ValuePattern.
            try
            {
                var cf = auto.ConditionFactory;
                var textNodes = el.FindAllDescendants(cf.ByControlType(ControlType.Text));
                if (textNodes.Length > 0)
                {
                    var sb = new System.Text.StringBuilder();
                    foreach (var node in textNodes.Take(40))
                    {
                        if (node.Properties.IsPassword.ValueOrDefault) continue;
                        string n = node.Properties.Name.ValueOrDefault ?? "";
                        if (!string.IsNullOrEmpty(n))
                        {
                            if (sb.Length > 0) sb.Append('\n');
                            sb.Append(n);
                            if (sb.Length >= 16384) break;
                        }
                    }
                    if (sb.Length > 0) return sb.ToString();
                }
            }
            catch { }
            return el.Properties.Name.ValueOrDefault;
        }, cancellationToken);
    }

    private static AutomationElement? FindLiveElement(UIA3Automation auto, WindowIdentity window, UiElementInfo target)
    {
        var root = auto.FromHandle(window.Hwnd);
        if (root is null) return null;
        var cf = auto.ConditionFactory;

        if (target.IsPrivate || target.IsPassword ||
            BuildWindowIdentity(window.Hwnd, false)?.MatchesSameWindow(window) != true) return null;
        if (string.IsNullOrWhiteSpace(target.AutomationId) && string.IsNullOrWhiteSpace(target.Name) &&
            target.ControlType is "Edit" or "Document")
        {
            var type = target.ControlType=="Edit" ? ControlType.Edit : ControlType.Document;
            var single = root.FindAllDescendants(cf.ByControlType(type)).Where(e =>
            {
                var r = e.Properties.BoundingRectangle.ValueOrDefault;
                return !e.Properties.IsPassword.ValueOrDefault && r.Contains((int)target.BoundsPx.Center.X,(int)target.BoundsPx.Center.Y);
            }).Take(2).ToArray();
            return single.Length == 1 ? single[0] : null;
        }
        var candidates = !string.IsNullOrWhiteSpace(target.AutomationId)
            ? root.FindAllDescendants(cf.ByAutomationId(target.AutomationId))
            : !string.IsNullOrWhiteSpace(target.Name)
                ? root.FindAllDescendants(cf.ByName(target.Name))
                : Array.Empty<AutomationElement>();
        var matches = candidates.Where(e =>
            e.Properties.ControlType.ValueOrDefault.ToString() == target.ControlType &&
            e.Properties.Name.ValueOrDefault == target.Name && !e.Properties.IsPassword.ValueOrDefault).Take(2).ToArray();
        if (matches.Length == 1) return matches[0];

        // Dynamic web/contenteditable boxes can clear or change their placeholder Name on focus/typing.
        // Fall back safely to unique AutomationId+ControlType or unique ControlType containing the original center.
        if (target.ControlType is "Edit" or "Document" or "Group" or "Custom")
        {
            if (!string.IsNullOrWhiteSpace(target.AutomationId))
            {
                var byAuto = candidates.Where(e =>
                    e.Properties.ControlType.ValueOrDefault.ToString() == target.ControlType &&
                    !e.Properties.IsPassword.ValueOrDefault).Take(2).ToArray();
                if (byAuto.Length == 1) return byAuto[0];
            }

            if (!target.BoundsPx.IsEmpty && Enum.TryParse<ControlType>(target.ControlType, out var parsedCt))
            {
                int cx = (int)Math.Round(target.BoundsPx.Center.X);
                int cy = (int)Math.Round(target.BoundsPx.Center.Y);
                var byBounds = root.FindAllDescendants(cf.ByControlType(parsedCt)).Where(e =>
                {
                    if (e.Properties.IsPassword.ValueOrDefault || !e.Properties.IsEnabled.ValueOrDefault) return false;
                    var r = e.Properties.BoundingRectangle.ValueOrDefault;
                    return !r.IsEmpty && r.Contains(cx, cy);
                }).Take(2).ToArray();
                if (byBounds.Length == 1) return byBounds[0];
            }
        }
        return null;
    }

    private static WindowIdentity? BuildWindowIdentity(nint hwnd, bool isForeground)
    {
        if (hwnd == 0) return null;
        if (!Win32Native.GetWindowRect(hwnd, out var rect)) return null;
        Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return null;

        string procName = "unknown";
        DateTimeOffset startTime = DateTimeOffset.MinValue;
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            procName = proc.ProcessName;
            try { startTime = new DateTimeOffset(proc.StartTime.ToUniversalTime(), TimeSpan.Zero); }
            catch { startTime = DateTimeOffset.UnixEpoch; }
        }
        catch { return null; }

        return new WindowIdentity(
            Hwnd: hwnd,
            ProcessId: (int)pid,
            ProcessStartTimeUtc: startTime,
            ProcessName: procName,
            Title: Win32Native.GetTitle(hwnd),
            BoundsPx: new RectD(rect.Left, rect.Top, Math.Max(0, rect.Width), Math.Max(0, rect.Height)),
            IsForeground: isForeground,
            IsMinimized: Win32Native.IsIconic(hwnd), IsMaximized: Win32Native.IsZoomed(hwnd));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_workerLock)
        {
            try { _workQueue?.CompleteAdding(); } catch { }
            _workQueue = null;
        }
    }
}
