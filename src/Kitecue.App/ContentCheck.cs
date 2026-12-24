using System.IO;
using System.Text.Json;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using Kitecue.Core;
using Kitecue.Windows;

namespace Kitecue.App;

internal sealed class ContentScript(string tool, string args,string? secondTool=null,string? secondArgs=null) : IModelProvider
{
    public string ProviderId=>"fixture";
    public string DisplayName=>"Content fixture";
    public Task<IReadOnlyList<ProviderModelInfo>> ListModelsAsync(CancellationToken ct)=>throw new NotSupportedException();
    public Task<CapabilityProbeResult> ProbeCapabilityAsync(string m,ModelRole r,CancellationToken ct)=>throw new NotSupportedException();
    private int calls;
    public string? Report;
    public async IAsyncEnumerable<ProviderStreamEvent> StreamTurnAsync(ProviderTurnRequest request,[EnumeratorCancellation]CancellationToken ct)
    {
        await Task.Delay(20,ct);
        int n=++calls;
        if(n>1)Report=request.Messages.LastOrDefault(x=>x.Role=="tool")?.Text;
        var name=n==1?tool:n==2&&secondTool!=null?secondTool:"finish_task";
        if(request.Tools?.Any(t=>t.Name==name)!=true)throw new InvalidOperationException($"Tool not offered: {name}");
        yield return new("tool_call", ToolCallId:"c"+n,ToolName:name,ToolArgumentsJson:n==1?args:n==2&&secondArgs!=null?secondArgs:"""{"summary":"Checked","verified":true}""");
        yield return new("done");
    }
}

public partial class App
{
    // Explicitly invoked local smoke test. Leave the new Notepad tab for visual review.
    private async Task<int> CheckScratchAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var clock=new SystemClock();
        using var broker=new UiaBroker(clock);
        using var overlay=new OverlayManager(()=>[]);
        var input=new WindowsInputController();
        var launcher=new AppDiscoveryLauncher();
        var policy=new AuthorityPolicy();
        policy.SetPermissionMode(SessionPermissionMode.SelectedApps,["Notepad"]);
        var reducer=new SessionReducer(clock);
        var observer=new DesktopObservationService(broker,new ScreenCaptureService(),overlay,reducer);
        var agent=new DesktopAgentOrchestrator(broker,input,launcher,overlay,observer,policy,reducer,new AgentConversationMemory(),new InterruptionController(),MonitorHelpers.GetMonitors,clock);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct=timeout.Token;
        var scratch=await launcher.LaunchSafeWithTargetAsync("Notepad",null,true,broker,ct);
        if(scratch==null || !scratch.Title.Contains("kitecue-note-",StringComparison.OrdinalIgnoreCase))return 2;
        await Task.Delay(500,ct);
        var current=await broker.GetForegroundWindowAsync(ct);
        if(current==null || !scratch.MatchesSameWindow(current) || scratch.Title!=current.Title)return 3;
        var v=CapabilityStatus.VerifiedForRole;
        var caps=new ModelCapabilityProfile("fixture","local",v,v,v,v,v,v,v,"offline");
        const string text="Kitecue  /  Voice control\n\n┌─────────┐     ┌───────────┐     ┌────────┐\n│  Speak  │ ──▶ │ Interpret │ ──▶ │   Act  │\n└─────────┘     └───────────┘     └───┬────┘\n                                     │\n                   ┌───────────┐     │\n                   │  Verify   │ ◀───┘\n                   └───────────┘";
        var script=new ContentScript("write_document",JsonSerializer.Serialize(new{text}));
        var result=await agent.RunTaskAsync(script,"local",caps,"Draw a diagram in this empty document",AssistantMode.Do,externalCt:ct);
        string? readback=await broker.ReadDocumentTextAsync(scratch,null,ct);
        bool ok=result.Verified && readback?.Replace("\r\n","\n").Replace('\r','\n').TrimEnd('\n')==text;
        File.WriteAllText(Path.Combine(folder,"result.txt"),$"Verified diagram: {ok}. Action verified: {result.Verified}.");
        return ok?0:1;
    }

    private async Task<int> CheckContentAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var box=new System.Windows.Controls.TextBox {AcceptsReturn=true,HorizontalScrollBarVisibility=ScrollBarVisibility.Auto, VerticalScrollBarVisibility=ScrollBarVisibility.Auto,FontSize=17,FontFamily=new System.Windows.Media.FontFamily("Consolas")};
        AutomationProperties.SetAutomationId(box,"scratch-text");
        AutomationProperties.SetName(box,"Scratch document");
        var win=new Window{Title="Document test",Content=box,Width=550,Height=350,WindowStartupLocation=WindowStartupLocation.CenterScreen,Topmost=true};
        win.Show();win.Activate();box.Focus();
        try
        {
            var clock=new SystemClock();
            using var broker=new UiaBroker(clock);
            using var overlay=new OverlayManager(()=>[]);
            var input=new WindowsInputController();
            var policy=new AuthorityPolicy();
            policy.SetPermissionMode(SessionPermissionMode.SelectedApps, [System.Diagnostics.Process.GetCurrentProcess().ProcessName]);
            var reducer=new SessionReducer(clock);
            var observer=new DesktopObservationService(broker,new ScreenCaptureService(),overlay,reducer);
            var agent=new DesktopAgentOrchestrator(broker,input,new AppDiscoveryLauncher(),overlay,observer,policy,reducer,new AgentConversationMemory(),new InterruptionController(),MonitorHelpers.GetMonitors,clock);
            var v=CapabilityStatus.VerifiedForRole;
            var caps=new ModelCapabilityProfile("fixture","local",v,v,v,v,v,v,v,"offline");
            using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var ct=cts.Token;
            async Task CheckFocus()
            {
                await Task.Delay(200,ct);
                if ((await broker.GetForegroundWindowAsync(ct))?.Hwnd!=new System.Windows.Interop.WindowInteropHelper(win).Handle)throw new Exception("Fixture not foreground");
            }
            const string text="┌───────┐     ┌────────┐\n│ Input │ ──▶ │ Output │\n└───────┘     └────────┘";
            await CheckFocus();
            var script=new ContentScript("write_document",JsonSerializer.Serialize(new{text}));
            var answer=await agent.RunTaskAsync(script,"local",caps,"Draw a diagram",AssistantMode.Do,externalCt:ct);
            var diagram=box.Text.Replace("\r\n","\n")==text;
            await CheckFocus();
            var second=new ContentScript("write_document","""{"text":"Do not replace"}""");
            var refusal=await agent.RunTaskAsync(second,"local",caps,"Draw a diagram",AssistantMode.Do,externalCt:ct);
            var preserved=box.Text.Replace("\r\n","\n")==text;
            box.Text=string.Join("\r\n",Enumerable.Range(1,160).Select(i=>$"Row {i}"));box.ScrollToHome();
            await CheckFocus();
            var down=await agent.ScrollForegroundAsync("down",4,ct);
            await CheckFocus();
            double offset=box.VerticalOffset;
            var up=await agent.ScrollForegroundAsync("up",2,ct);
            await CheckFocus();
            double offset2=box.VerticalOffset;
            var ok=diagram&&preserved&&answer.Verified&&!refusal.Verified&&offset>0&&offset2<offset&&down.Verified&&up.Verified;
            File.WriteAllText(Path.Combine(folder,"content.json"),JsonSerializer.Serialize(new{ok,diagram,preserved,answer.Verified,script.Report,down=down.Message,up=up.Message,offset,offset2}));
            return ok?0:1;
        }
        finally{win.Close();}
    }
}
