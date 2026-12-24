using System.IO;
using System.Speech.Synthesis;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Kitecue.Audio;
using Kitecue.Core;
using Kitecue.Windows;

namespace Kitecue.App;

public partial class App
{
    // Uses the production overlay + voice turn. The only injected input is a synthetic WAV.
    private async Task<int> CheckOverlayAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        static void Snapshot(Window w, string dest)
        {
            w.UpdateLayout();
            var image = new RenderTargetBitmap((int)Math.Ceiling(w.ActualWidth), (int)Math.Ceiling(w.ActualHeight), 96,96,PixelFormats.Pbgra32);
            image.Render(w);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(dest);
            png.Save(file);
        }
        var clock = new SystemClock();
        var view = _controlStrip = new CompactControlWindow();
        var wav = Path.Combine(folder, "voice-sample.wav");
        using var broker = _uia = new UiaBroker(clock);
        using var overlay = new OverlayManager(() => Array.Empty<RectD>());
        var policy = new AuthorityPolicy();
        var reducer = new SessionReducer(clock);
        var input = _input = new WindowsInputController();
        var capture = new ScreenCaptureService();
        var launcher = new AppDiscoveryLauncher();
        var effects = new EffectExecutor(reducer, policy, broker, input, overlay, clock, MonitorHelpers.GetMonitors);
        await using var controller = _controller = new AssistantController(reducer, policy, effects, broker, capture, launcher, overlay, clock);
        InitializeDesktopAgent(broker, capture, input, launcher, overlay, policy, reducer, clock);
        view.ShowActivated = false;
        view.Left = -15000;
        view.Show();
        await Task.Delay(180);
        Snapshot(view, Path.Combine(folder, "ready.png"));
        var settings = new SettingsWindow(new KitecueSettings(), new DpapiCredentialStore()) { WindowStartupLocation=WindowStartupLocation.Manual, Left=-15000, ShowActivated=false, ShowInTaskbar=false };
        settings.Show();
        await Task.Delay(100);
        Snapshot(settings, Path.Combine(folder, "settings.png"));
        var tabs = ((System.Windows.Controls.DockPanel)settings.Content).Children.OfType<System.Windows.Controls.TabControl>().Single();
        tabs.SelectedIndex=1;
        var content=(System.Windows.Controls.StackPanel)((System.Windows.Controls.ScrollViewer)((System.Windows.Controls.TabItem)tabs.SelectedItem).Content).Content;
        var providers=content.Children.OfType<System.Windows.Controls.ComboBox>().Single();
        if (providers.Items.Count != 4 || providers.Items.Cast<object>().Any(item =>
                item.ToString()?.Contains("Gemini", StringComparison.OrdinalIgnoreCase) == true))
            throw new InvalidOperationException("Provider selector contains an unexpected option.");
        providers.SelectedIndex=3;
        await Task.Delay(100);
        Snapshot(settings,Path.Combine(folder,"provider3.png"));
        settings.Close();
        using (var voice = new SpeechSynthesizer())
        {
            voice.SetOutputToWaveFile(wav);
            voice.Speak("Can you hear me?");
        }
        var samples = ReplayAudioSource.LoadWavAs16kMono(wav);
        File.Delete(wav);
        var source = new ReplayAudioSource(clock);
        var run = RunTurnAsync(replay:source);
        async Task WaitListening()
        {
            for (var i=0; i<200 && view.Meter.Visibility!=Visibility.Visible; i++) await Task.Delay(25);
            if (view.Meter.Visibility!=Visibility.Visible) throw new Exception("Meter missing: "+view.Reply.Text);
        }
        await WaitListening();
        double peak = 0;
        for (int i=0; i<samples.Length; i+=512)
        {
            source.FeedSamples16kMono(samples.AsSpan(i,Math.Min(512,samples.Length-i)),0);
            await Task.Delay(32);
            if (view.Meter.Value > peak)
            {
                peak = view.Meter.Value;
                Snapshot(view,Path.Combine(folder,"listening.png"));
            }
        }
        bool live = peak > 0;
        source.FeedSamples16kMono(Array.Empty<float>(),1100);
        await run;
        await Task.Delay(100);
        Snapshot(view,Path.Combine(folder,"answer.png"));
        bool heard = view.Reply.Text.Contains("Yes, I can hear you") && !source.IsCapturing;
        var next = new ReplayAudioSource(clock);
        var interrupted = RunTurnAsync(replay:next);
        await WaitListening();
        StopTurn("Test interruption");
        await interrupted;
        bool stopped = !next.IsCapturing && view.Headline.Text == "Stopped";
        await RunTurnAsync("What time is it?");
        bool typed = view.Reply.Text.Contains(':') && view.Heard.Text.StartsWith("You:");
        File.WriteAllText(Path.Combine(folder,"result.txt"), $"meter={live} heard={heard} stopped={stopped} typed={typed}");
        view.SetSession(true,false,"Listening");
        view.SetAgentState(DesktopAgentState.Working);
        view.Display("Working","Looking for recent projects in Kdenlive…","Open my latest project.", busy:true);
        await Task.Delay(240);
        Snapshot(view,Path.Combine(folder,"working-example.png"));
        view.SetAgentState(DesktopAgentState.Done);
        view.Display("Done","Yes, I can hear you.","Can you hear me?");
        await Task.Delay(240);
        Snapshot(view,Path.Combine(folder,"reply-example.png"));
        Snapshot(view.Replies,Path.Combine(folder,"floating.png"));
        view.Replies.TryCommand("set your text to 38",false);
        await Task.Delay(180);
        Snapshot(view.Replies,Path.Combine(folder,"large.png"));
        view.Close();
        return live && heard && stopped && typed ? 0 : 1;
    }
}
