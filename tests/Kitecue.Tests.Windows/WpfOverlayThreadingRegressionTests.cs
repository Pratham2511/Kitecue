using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Kitecue.App;
using Kitecue.Core;
using Kitecue.Windows;
using Xunit;

namespace Kitecue.Tests.Windows;

[Collection("WpfApp")]
public sealed class WpfOverlayThreadingRegressionTests
{
    [Theory]
    [InlineData("Wait, don't write anything.", "Cancel")]
    [InlineData("Stop!", "Cancel")]
    [InlineData("Stop session", "End")]
    [InlineData("Hold on", "Pause")]
    [InlineData("Let me review it", "Pause")]
    [InlineData("Type the words stop recording", "Request")]
    [InlineData("Actually, open my profile", "Correction")]
    [InlineData("And open my latest project", "Request")]
    [InlineData("Continue", "Resume")]
    [InlineData("Mute", "Mute")]
    public void RoutesSpeechLocally(string phrase,string expected) =>
        Assert.Equal(expected,UtteranceRouter.Classify(phrase).ToString());

    private static readonly Lazy<(Dispatcher Dispatcher, Thread Thread)> SharedSta = new(() =>
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sta = new Thread(() =>
        {
            var disp = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(disp));
            if (System.Windows.Application.Current is null)
            {
                _ = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            }
            disp.BeginInvoke(() => ready.TrySetResult(disp));
            Dispatcher.Run();
        })
        {
            IsBackground = true,
            Name = "Kitecue.Test.STA"
        };
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        return (ready.Task.GetAwaiter().GetResult(), sta);
    });

    private static Task RunWithStaDispatcherAsync(Func<Dispatcher, Task> body)
    {
        var (dispatcher, _) = SharedSta.Value;
        return body(dispatcher);
    }

    [Fact]
    [Trait("Category", "WindowsUI")]
    public async Task BackgroundOverlayBounds_ConcurrentMoveVisibilityDpiCaptureAndShutdown_NeverThrowsCrossThreadError()
    {
        await RunWithStaDispatcherAsync(async dispatcher =>
        {
            CompactControlWindow? control = null;
            OverlayManager? overlay = null;
            Window? targetFixture = null;
            nint targetHwnd = 0;

            await dispatcher.InvokeAsync(() =>
            {
                control = new CompactControlWindow
                {
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = 120,
                    Top = 40
                };
                control.Show();

                targetFixture = new Window
                {
                    Title = "Threading Capture Target",
                    Width = 360,
                    Height = 240,
                    Left = 220,
                    Top = 180,
                    Content = new TextBlock { Text = "Safe Background Capture Surface", Margin = new Thickness(20) }
                };
                targetFixture.Show();
                targetHwnd = new WindowInteropHelper(targetFixture).Handle;

                overlay = new OverlayManager(
                    () =>
                    {
                        var b = control.GetBoundsPx();
                        return b.IsEmpty ? Array.Empty<RectD>() : [b];
                    },
                    dispatcher);
            });

            try
            {
                // 1. Exact 0.4.0 failing call chain from a ThreadPool background thread:
                //    OverlayManager.GetOverlayBoundsPx() -> App callback -> CompactControlWindow.GetBoundsPx()
                var initialBounds = await Task.Run(() => overlay!.GetOverlayBoundsPx());
                Assert.Single(initialBounds);
                Assert.False(initialBounds[0].IsEmpty);
                Assert.True(initialBounds[0].Width >= 200);
                Assert.True(initialBounds[0].Height >= 25);

                // 2. Concurrent screen capture + UIA observation + overlay movement + monitor rebuild + visibility changes
                var clock = new SystemClock();
                using var uia = new UiaBroker(clock);
                var capture = new ScreenCaptureService();
                var reducer = new SessionReducer(clock);
                var observer = new DesktopObservationService(uia, capture, overlay!, reducer);
                var targetWinId = new WindowIdentity(
                    targetHwnd, Environment.ProcessId, DateTimeOffset.UtcNow, "Kitecue", "Threading Capture Target",
                    MonitorHelpers.GetWindowBoundsPx(targetHwnd), true, false);

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var workers = Enumerable.Range(0, 6).Select(workerId => Task.Run(async () =>
                {
                    int i = 0;
                    while (!cts.IsCancellationRequested)
                    {
                        var bounds = overlay!.GetOverlayBoundsPx();
                        foreach (var r in bounds)
                        {
                            Assert.True(r.Width > 0 && r.Height > 0);
                        }

                        if (workerId == 0 && i % 4 == 0)
                        {
                            // Background screen capture calls _overlay.GetOverlayBoundsPx() at DesktopObservationService.cs:117!
                            _ = await observer.CaptureWindowAsync(targetWinId, maxDimensionPx: 640);
                        }
                        else if (workerId == 1 && i % 3 == 0)
                        {
                            _ = await observer.ObserveWindowAsync(targetWinId, forceFresh: true);
                        }
                        else if (i % 5 == 0)
                        {
                            overlay.ShowHighlight(new RectD(200 + (i % 80), 200, 120, 44), $"W{workerId}-{i}", animatePointer: true, PointerSpeed.Fast);
                        }
                        else if (i % 7 == 0)
                        {
                            overlay.PulseTarget(new RectD(260, 240, 60, 32), "Pulse");
                        }
                        else if (i % 11 == 0)
                        {
                            overlay.ClearAnnotations();
                        }

                        // Background reads/updates of Mode & Level
                        _ = control!.ManualModeOverride;
                        control.Level(-35.0 + (i % 15));

                        i++;
                        await Task.Delay(8).ConfigureAwait(false);
                    }
                })).ToArray();

                for (int step = 0; step < 12; step++)
                {
                    int s = step;
                    await dispatcher.InvokeAsync(() =>
                    {
                        control!.Left = 100 + s * 15;
                        control.Top = 30 + s * 8;
                        if (s % 4 == 2) control.Hide();
                        else if (!control.IsVisible) control.Show();
                    });
                    if (s == 5)
                    {
                        // Simulate monitor/DPI change rebuild from background thread while workers run
                        await Task.Run(() => overlay!.RebuildMonitors());
                    }
                    await Task.Delay(25).ConfigureAwait(false);
                }

                // Verify moved cached bounds match live physical bounds
                RectD uiBounds = default;
                await dispatcher.InvokeAsync(() =>
                {
                    if (!control!.IsVisible) control.Show();
                    control.Left = 310;
                    control.Top = 95;
                    control.UpdateLayout();
                    uiBounds = control.GetBoundsPx();
                });
                await Task.Delay(30).ConfigureAwait(false);

                var bgBoundsAfterMove = await Task.Run(() => control!.GetBoundsPx());
                Assert.False(bgBoundsAfterMove.IsEmpty);
                Assert.Equal(uiBounds.X, bgBoundsAfterMove.X, precision: 2);
                Assert.Equal(uiBounds.Y, bgBoundsAfterMove.Y, precision: 2);

                // When hidden, cached bounds must report empty
                await dispatcher.InvokeAsync(() => control!.Hide());
                await Task.Delay(20).ConfigureAwait(false);
                var hiddenBounds = await Task.Run(() => overlay!.GetOverlayBoundsPx());
                Assert.Empty(hiddenBounds);

                cts.Cancel();
                await Task.WhenAll(workers).ConfigureAwait(false);

                // 3. Pending confirmation dialog from background thread resolved safely on window close (no deadlock!)
                await dispatcher.InvokeAsync(() => control!.Show());
                var confirmTask = Task.Run(() =>
                    control!.PromptConfirmationAsync(new ConfirmationRequest("close_window", "Unsaved work", "Test"), CancellationToken.None));
                await Task.Delay(60).ConfigureAwait(false);

                await dispatcher.InvokeAsync(() =>
                {
                    control!.Close();
                    overlay!.Dispose();
                });

                bool approvedOnClose = await confirmTask.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.False(approvedOnClose);

                var postCloseBounds = await Task.Run(() => control!.GetBoundsPx());
                Assert.True(postCloseBounds.IsEmpty);
                await Task.Run(() => overlay!.ClearAnnotations());
            }
            finally
            {
                await dispatcher.InvokeAsync(() => { try { targetFixture?.Close(); } catch { } });
            }
        });
    }
}
