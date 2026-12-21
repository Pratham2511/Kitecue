using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Kitecue.Core;
using Kitecue.Windows;

namespace Kitecue.App;

internal sealed class SessionBoundary(UiaBroker u,WindowIdentity win,string[] names) : IUiaBroker, IInput,IOverlayPresenter,IAppLauncher {
 public UiObservation? Latest;
 public int Attempts;
 public Task<WindowIdentity?> GetForegroundWindowAsync(CancellationToken ct)=>Task.FromResult<WindowIdentity?>(win);
 public Task<IReadOnlyList<WindowIdentity>> ListTopLevelWindowsAsync(CancellationToken ct)=>Task.FromResult<IReadOnlyList<WindowIdentity>>([win]);
 public async Task<UiObservation?> ObserveWindowAsync(WindowIdentity w,long id,CancellationToken ct) {
   if(!win.MatchesSameWindow(w))throw new InvalidOperationException();
   var obs=await u.ObserveWindowAsync(win,id,ct);
   Latest = obs;
   return obs;
 }
 public Task<bool> InvokeAsync(WindowIdentity w,UiElementInfo e,CancellationToken ct){
   if(!win.MatchesSameWindow(w)||!names.Contains(e.Name)||++Attempts>2)return Task.FromResult(false);

   return u.InvokeAsync(win,e,ct);
 }
 public Task<bool> SetValueAsync(WindowIdentity w,UiElementInfo e,string s,CancellationToken ct)=>Task.FromResult(false);
 public Task<bool> ToggleAsync(WindowIdentity w,UiElementInfo e,CancellationToken ct)=>Task.FromResult(false);
 public Task<bool> SelectAsync(WindowIdentity w,UiElementInfo e,CancellationToken ct)=>Task.FromResult(false);
 public Task<bool> ScrollAsync(WindowIdentity w,UiElementInfo e,int i,CancellationToken ct)=>Task.FromResult(false);
 public Task<string?> ReadElementValueOrNameAsync(WindowIdentity w,string s,CancellationToken ct)=>Task.FromResult<string?>(null);
 public Task<bool> FocusWindowAsync(WindowIdentity w,CancellationToken ct)=>Task.FromResult(false);
 public Task<bool> HitTestPointBelongsToWindowAsync(PointD p,WindowIdentity w,CancellationToken ct){return Task.FromResult(false);}
 public Task<bool> ClickAsync(PointD p,CancellationToken ct)=>Task.FromResult(false);
 public Task<bool> TypeTextAsync(string s,CancellationToken ct){return Task.FromResult(false);}
 public Task<bool> SendHotkeyAsync(IReadOnlyList<ushort> v,CancellationToken ct)=>Task.FromResult(false);
 public void ReleaseAllOwnedInput(){}
 public void ShowHighlight(RectD r,string s,bool a,PointerSpeed p){}
 public void PulseTarget(RectD r,string s){}
 public void ClearAnnotations(){}
 public IReadOnlyList<RectD> GetOverlayBoundsPx()=>[];
 public IReadOnlyList<InstalledApp> DiscoverApps()=>[];
 public Task<WindowIdentity?> FocusOrLaunchAsync(string q,IUiaBroker uia,CancellationToken ct)=>Task.FromResult<WindowIdentity?>(null);
 public void Dispose(){}
}

// The observer is restricted to the fixture HWND. All global input and launching are disabled.
internal sealed class SessionScript(SessionBoundary boundary,string[] controls,string[] proofs) : IModelProvider
{
    public string ProviderId => "offline";
    public string DisplayName => "Offline";
    public Task<IReadOnlyList<ProviderModelInfo>> ListModelsAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task<CapabilityProbeResult> ProbeCapabilityAsync(string m,ModelRole role,CancellationToken ct) => throw new NotSupportedException();
    public int Requests, Running, Concurrent;
    public async IAsyncEnumerable<ProviderStreamEvent> StreamTurnAsync(ProviderTurnRequest request,[EnumeratorCancellation] CancellationToken ct)
    {
        var n = Interlocked.Increment(ref Requests);
        if (Interlocked.Increment(ref Running)>1) Concurrent++;
        try
        {
            await Task.Delay(140,ct);
            var index = Math.Min(1,(n-1)/3);
            var button = boundary.Latest!.Elements.Single(e=>e.ControlType=="Button" && e.Name==controls[index]);
            var (name,json) = ((n-1)%3) switch
            {
                0 => ("click_element", JsonSerializer.Serialize(new { element_id=button.ElementId })),
                1 => ("verify_action", JsonSerializer.Serialize(new { expected_text=proofs[index] })),
                _ => ("finish_task", JsonSerializer.Serialize(new { summary=proofs[index], verified=false }))
            };
            yield return new("tool_call",ToolName:name,ToolCallId:"call"+n,ToolArgumentsJson:json);
            yield return new("done");
        }
        finally { Interlocked.Decrement(ref Running); }
    }
}

public partial class App
{
    private async Task<int> CheckSessionAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var clock = new SystemClock();
        var names = new[]{"Recent projects "+Random.Shared.Next(1000,9999),"Profile "+Random.Shared.Next(1000,9999)};
        var proofs = new[]{"Project list visible","Account page visible"};
        var events = new List<int>();
        var panel = new StackPanel();
        var label = new TextBlock{Text="Waiting"};
        var buttons = names.Select((n,i)=>
        {
            var button = new System.Windows.Controls.Button{ Content=n, Height=45 };
            button.Click += (_,_)=>{events.Add(i);label.Text=proofs[i];};
            return button;
        }).ToArray();
        foreach(var b in buttons.OrderBy(_=>Random.Shared.Next())) panel.Children.Add(b);
        panel.Children.Add(label);
        var fixture = new Window { Title="Session test", Content=panel, ShowActivated=false, ShowInTaskbar=false,
            Left=125,Top=190,Width=300,Height=200 };
        var view = _controlStrip = new CompactControlWindow {Left=-15000};
        fixture.Show();
        view.Show();
        await Task.Delay(250);
        using var broker = _uia = new UiaBroker(clock);
        var handle = new WindowInteropHelper(fixture).Handle;
        var win = (await broker.ListTopLevelWindowsAsync(default)).Single(w=>w.Hwnd==handle && w.ProcessId==Environment.ProcessId);
        var guard = new SessionBoundary(broker,win,names);
        var policy = new AuthorityPolicy();
        var reducer = new SessionReducer(clock);
        var capture = new ScreenCaptureService();
        var effects = new EffectExecutor(reducer,policy,guard,guard,guard,clock,MonitorHelpers.GetMonitors);
        await using var controller = _controller = new AssistantController(reducer,policy,effects,guard,capture,guard,guard,clock);
        InitializeDesktopAgent(guard,capture,guard,new AppDiscoveryLauncher(),guard,policy,reducer,clock);
        _agent!.CustomAppLauncher = (_,_,_,_)=>Task.FromResult<WindowIdentity?>(null);
        var script = new SessionScript(guard,names,proofs);
        TestProviderOverride = script;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        async Task Until(Func<bool> condition)
        {
            while(!condition()) await Task.Delay(15,limit.Token);
        }
        Route("Click recent projects",true);
        await Until(()=>script.Running==1 || !_pumping);
        Route("And click profile",true);
        Route("And click profile",true);
        await Until(()=>!_pumping);
        bool queued = events.SequenceEqual(new[]{0,1}) && script.Concurrent==0 && script.Requests==6 && view.Reply.Text==proofs[1];
        string last = view.Reply.Text;
        Route("Click the first item",true);
        await Until(()=>script.Running==1 || !_pumping);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        Route("Wait, don't write anything.",true);
        await Until(()=>!_pumping);
        long stopMs=timer.ElapsedMilliseconds;
        bool cancelled = events.Count==2 && guard.Attempts==2 && _turn==null && _pendingCommands.Count==0;
        Route("Click the second item",true);
        await Until(()=>script.Running==1 || !_pumping);
        Route("Pause",true);
        await Until(()=>!_pumping);
        bool paused=_agent.HasPausedTask;
        Route("Continue",true);
        await Until(()=>script.Running==1 || !_pumping);
        bool resumed=script.Running==1;
        Route("Cancel",true);
        await Until(()=>!_pumping);
        bool cleared=!_agent.HasPausedTask;
        bool ok = queued && paused && resumed && cancelled && cleared && guard.Attempts==2;
        File.WriteAllText(Path.Combine(folder,"session.json"),JsonSerializer.Serialize(new{ok,events,queued,last,script.Concurrent,script.Requests,cancelled,stopMs,paused,resumed,cleared}));
        fixture.Close();
        view.Close();
        return ok?0:1;
    }
}
