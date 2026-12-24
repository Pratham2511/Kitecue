using System.Diagnostics;
using System.IO;
using System.Windows;
using Kitecue.Core;
using Kitecue.Kdenlive;

namespace Kitecue.App;

public partial class App
{
    private async Task<int> CheckTimelineAsync(string folder)
    {
        var input=Path.Combine(folder,"practice.kdenlive");
        var original=System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(input));
        var clock=new SystemClock();
        using var broker=new Kitecue.Windows.UiaBroker(clock);
        using var overlay=new OverlayManager(()=>[]);
        var capture=new Kitecue.Windows.ScreenCaptureService();
        var reducer=new SessionReducer(clock);
        var policy=new AuthorityPolicy();
        policy.SetPermissionMode(SessionPermissionMode.SelectedApps,["kdenlive"]);
        var view=_controlStrip=new CompactControlWindow();
        InitializeDesktopAgent(broker,capture,new Kitecue.Windows.WindowsInputController(),new Kitecue.Windows.AppDiscoveryLauncher(),overlay,policy,reducer,clock);
        ConnectTimeline(view);
        Attach(input,TimelineEdit.Describe(input),false);
        var script=new ContentScript("edit_timeline","""{"operations":[{"op":"trim","start":0,"end":12},{"op":"title","text":"Field notes","start":1,"end":3,"color":"#FFFFFF"},{"op":"card","text":"Take two","start":4,"end":6,"color":"#FEDCBA","background":"#202830"},{"op":"recolor","text":"Field notes","color":"#FFA033"}]}""");
        var v=CapabilityStatus.VerifiedForRole;
        var caps=new ModelCapabilityProfile("fixture","local",v,v,v,v,v,v,v,"offline");
        var answer=await _agent!.RunTaskAsync(script,"local",caps,"Trim the attached timeline and add a title and a card",AssistantMode.Do);
        bool ok=answer.Verified && _hasDraft && File.Exists(_timeline) && _timeline!=input &&
            File.ReadAllText(_timeline).Contains("Field notes") && File.ReadAllText(_timeline).Contains("Take two") &&
            File.ReadAllText(_timeline).Contains("255,160,51,255") &&
            original.SequenceEqual(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(input)));
        File.WriteAllText(Path.Combine(folder,"check.txt"),$"{ok}: {answer.Reply}");
        view.Close();
        return ok?0:1;
    }

    private string? _timeline;
    private bool _hasDraft;
    private bool _selectingTimeline;
    private void ConnectTimeline(CompactControlWindow view)
    {
        view.PickTimeline.Click+=(_,_)=>PickProject();
        view.DetachTimeline.Click+=(_,_)=>{
            if(_turn!=null || _selectingTimeline)return;
            Attach(null,null,false);
            view.Replies.Present("Project detached.");
        };
        view.OpenDraft.Click+=(_,_)=>OpenReview();
        _agent!.EditTimeline=async (ops,ct)=>{
            var input=await Dispatcher.InvokeAsync(()=>_timeline);
            if(input==null)throw new InvalidOperationException("Select a project first.");
            var path=Path.Combine(Path.GetDirectoryName(input)!,$"Kitecue draft {DateTime.Now:yyyy-MM-dd HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.kdenlive");
            var info=await Task.Run(()=>{
                TimelineEdit.Apply(input,path,ops,ct);
                return TimelineEdit.Describe(path);
            },ct);
            await Dispatcher.InvokeAsync(()=>{
                if(input==_timeline&&!ct.IsCancellationRequested)Attach(path,info,true);
            });
            return $"Draft ready · {info}. Say “Open draft” to review in Kdenlive.";
        };
    }

    private void Attach(string? file,string? info,bool draft)
    {
        var view=_controlStrip!;
        if(!_hasDraft || !draft) _agent?.ClearPausedTask();
        _timeline=file;
        _hasDraft=draft;
        _agent!.TimelineInfo=info;
        view.DetachTimeline.Visibility=file!=null?Visibility.Visible:Visibility.Collapsed;
        view.OpenDraft.Visibility=draft?Visibility.Visible:Visibility.Collapsed;
        view.TimelineName.Text=Path.GetFileNameWithoutExtension(file)??"";
        view.TimelineName.ToolTip=file;
    }

    private async void PickProject()
    {
        if(_turn!=null || _selectingTimeline) return;
        _selectingTimeline=true;
        try
        {
            var picker=new Microsoft.Win32.OpenFileDialog{Title="Choose a saved timeline for a new draft",Filter="Kdenlive projects|*.kdenlive",CheckFileExists=true,Multiselect=false};
            if(picker.ShowDialog()!=true)return;
            var path=picker.FileName;
            var info=await Task.Run(()=>TimelineEdit.Describe(path));
            Attach(path,info,false);
            _controlStrip!.Options.Visibility=Visibility.Collapsed;
            _controlStrip.Replies.Present($"Attached · {info}. Try “Trim the timeline from 5 to 15 seconds.”");
        }
        catch(Exception e){_controlStrip?.Replies.Present("Cannot attach this project. "+e.Message);}
        finally{_selectingTimeline=false;}
    }

    private void OpenReview()
    {
        if(!_hasDraft || !File.Exists(_timeline)){_controlStrip?.Replies.Present("No draft is ready yet.");return;}
        try
        {
            var executable=KdenliveLocator.Discover(probeVersion:false)?.KdenliveExe??throw new FileNotFoundException("Kdenlive is not installed.");
            var start=new ProcessStartInfo(executable){UseShellExecute=false};
            start.ArgumentList.Add(_timeline);
            Process.Start(start)?.Dispose();
            _controlStrip!.Options.Visibility=Visibility.Collapsed;
            _controlStrip.Replies.Present("Opening "+Path.GetFileName(_timeline));
        }
        catch(Exception e){_controlStrip?.Replies.Present("Couldn't open the draft. "+e.Message);}
    }

    private bool TryTimelineCommand(string text)
    {
        switch(ReplyStyle.Clean(text))
        {
            case "attach project": case "attach kdenlive project": case "choose kdenlive project":
                PickProject();return true;
            case "open draft": case "open the draft": case "review draft":
                if(_turn==null && (_controlStrip?.ManualModeOverride is null or AssistantMode.Do) && SettingsStore.Load().PermissionMode!=SessionPermissionMode.ViewOnly)OpenReview();
                return true;
            default:return false;
        }
    }
}