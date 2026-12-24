using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using Kitecue.Core;
using Kitecue.Windows;

namespace Kitecue.App;

public partial class App
{
    // This opt-in smoke test targets only a disposable surface owned by the test process.
    private async Task<int> CheckDragAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var area=new System.Windows.Controls.Grid { Background=System.Windows.Media.Brushes.AliceBlue };
        var label=new System.Windows.Controls.TextBlock { Text="Testing drag    ●    →    ○", FontSize=22,
            VerticalAlignment=VerticalAlignment.Center, HorizontalAlignment=System.Windows.HorizontalAlignment.Center };
        area.Children.Add(label);
        var win=new Window { Title="Drag test surface", Content=area, Width=500, Height=280,
            WindowStartupLocation=WindowStartupLocation.CenterScreen, Topmost=true, ResizeMode=ResizeMode.NoResize };
        bool down=false,dropped=false;
        int moves=0;
        area.MouseLeftButtonDown+=(_,e)=>{ down=e.GetPosition(area).X<area.ActualWidth*.35; if(down)area.CaptureMouse(); };
        area.MouseMove+=(_,e)=>{ if(down && e.LeftButton==System.Windows.Input.MouseButtonState.Pressed)moves++; };
        area.MouseLeftButtonUp+=(_,e)=>{
            dropped=down && moves>1 && e.GetPosition(area).X>area.ActualWidth*.65;
            down=false;
            area.ReleaseMouseCapture();
            if(dropped)label.Text="Dropped";
        };
        win.Show();
        win.Activate();
        var input=new WindowsInputController();
        try
        {
            var clock=new SystemClock();
            using var broker=new UiaBroker(clock);
            using var overlay=new OverlayManager(()=>[]);
            var policy=new AuthorityPolicy();
            using var self=System.Diagnostics.Process.GetCurrentProcess();
            policy.SetPermissionMode(SessionPermissionMode.SelectedApps,[self.ProcessName]);
            var reducer=new SessionReducer(clock);
            var observer=new DesktopObservationService(broker,null,overlay,reducer);
            var agent=new DesktopAgentOrchestrator(broker,input,new AppDiscoveryLauncher(),overlay,observer,policy,reducer,
                new AgentConversationMemory(),new InterruptionController(),MonitorHelpers.GetMonitors,clock);
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await Task.Delay(300,timeout.Token);
            var hwnd=new WindowInteropHelper(win).Handle;
            if (!win.IsVisible) win.Show();
            MonitorHelpers.TryFocusWindow(hwnd);
            await Task.Delay(200,timeout.Token);
            if ((await broker.GetForegroundWindowAsync(timeout.Token))?.Hwnd!=hwnd) return 2;
            var v=CapabilityStatus.VerifiedForRole;
            var caps=new ModelCapabilityProfile("fixture","local",v,v,v,v,v,v,v,"offline");
            var script=new ContentScript("drag_and_drop","""{"from_norm_x":0.25,"from_norm_y":0.55,"to_norm_x":0.75,"to_norm_y":0.55}""",
                "verify_action","""{"expected_text":"Dropped"}""");
            var result=await agent.RunTaskAsync(script,"local",caps,"Drag left to right",AssistantMode.Do,externalCt:timeout.Token);
            File.WriteAllText(Path.Combine(folder,"drag.json"),JsonSerializer.Serialize(new{moves,dropped,result.Verified}));
            return dropped && result.Verified ? 0 : 1;
        }
        finally { input.ReleaseAllOwnedInput();win.Close(); }
    }
}
