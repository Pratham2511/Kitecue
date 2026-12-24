using System.Text.Json;
using System.Text.RegularExpressions;

namespace Kitecue.Core;

public sealed partial class DesktopAgentOrchestrator
{
    public static (string direction,int amount)? ParseScroll(string command)
    {
        var m=Regex.Match(command.Trim().ToLowerInvariant().TrimEnd('.', '!', '?'),
            @"^(?:(?:please|can you|could you) )?scroll (?:the page )?(up|down|left|right)(?: (?:by )?([1-9]|10)(?: (?:steps?|notches?))?| (a little|a bit|more|again|a lot))?(?: please)?$");
        if (!m.Success) return null;
        var amount=m.Groups[3].Value switch { "a little" or "a bit"=>1,"a lot"=>8,_=>3 };
        if(m.Groups[2].Success)amount=int.Parse(m.Groups[2].Value);
        return (m.Groups[1].Value, amount);
    }

    public async Task<ToolExecutionOutcome> ScrollForegroundAsync(string direction,int amount,CancellationToken token)
    {
        var (gen,turn)=_interruption.BeginTurn();
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,turn);
        var ct=linked.Token;
        var win=await _uia.GetForegroundWindowAsync(ct).ConfigureAwait(false);
        if(win==null||IsKitecueOwnChrome(win))return Fail("Bring the page or document to the front first.");
        if(WaitForSpeechAsync!=null)await WaitForSpeechAsync(ct).ConfigureAwait(false);
        return await ExecuteValidatedToolAsync(new("local-scroll","scroll",JsonSerializer.Serialize(new{direction,amount})),
            AssistantMode.Do,false,gen,win,_=>{},null,null,null,false,30_000,ct).ConfigureAwait(false);
    }

    private async Task<ToolExecutionOutcome> ScrollPageAsync(WindowIdentity window,UiElementInfo? requested,JsonElement args,ScreenStateTracker? screenTracker,CancellationToken ct)
    {
        string direction=GetString(args,"direction")!;
        int amount=args.TryGetProperty("amount",out var n)?n.GetInt32():3;
        bool horizontal=direction is "left" or "right";
        int sign=direction is "up" or "left"?-1:1;
        if(!await EnsureForegroundAsync(window,ct).ConfigureAwait(false)) return Fail("Activate the target window first.");
        var start=await _observer.ObserveWindowAsync(window,ct:ct).ConfigureAwait(false);
        if(start==null)return Fail("Could not inspect the scroll area.");
        var frame=start.Ui.Window.BoundsPx;
        bool usable(UiElementInfo e)=>e.IsEnabled&&!e.IsPrivate&&!e.IsPassword&&!e.IsOffscreen&&e.BoundsPx.Intersect(frame).Area>0;
        double? position(UiElementInfo e)=>horizontal?e.ScrollX:e.ScrollY;
        var target=requested!=null ? ReResolveElement(start.Ui,requested) :
            start.Ui.Elements.Where(usable).Where(e=>position(e)!=null || e.ControlType=="Document")
                .OrderByDescending(e=>e.BoundsPx.Intersect(frame).Area).FirstOrDefault();
        if(requested!=null && (target==null||!usable(target)||target.Name!=requested.Name))return Fail("The scroll target moved. Inspect again.");
        var area=target?.BoundsPx.Intersect(frame)??frame;
        bool active(WindowIdentity? w)=>w!=null&&window.MatchesSameWindow(w);
        var points=new[]{area.Center,new PointD(area.X+area.Width*.35,area.Y+area.Height*.65),new PointD(area.X+area.Width*.7,area.Y+area.Height*.55)};
        PointD? point=null;
        foreach(var p in points)
            if(VerifyClickPointSafe(p,window,out _) && await _uia.HitTestPointBelongsToWindowAsync(p,window,ct).ConfigureAwait(false)){point=p;break;}
        if(point==null || !active(await _uia.GetForegroundWindowAsync(ct).ConfigureAwait(false)))return Fail("The scroll area is covered or lost focus.");
        bool sent=false;
        if(!horizontal && target?.ScrollY is >=0)
        {
            try { sent=await _uia.ScrollAsync(window,target,sign*amount,ct).ConfigureAwait(false); }
            catch(TimeoutException){return Fail("Scroll timed out. Check the page before retrying.");}
            catch(System.Runtime.InteropServices.COMException){return Fail("The application stopped responding during scrolling. Check the page.");}
        }
        if(!sent)
        {
            if(!active(await _uia.GetForegroundWindowAsync(ct).ConfigureAwait(false))||
                !await _uia.HitTestPointBelongsToWindowAsync(point.Value,window,ct).ConfigureAwait(false))
                return Fail("The target changed before scroll.");
            sent=horizontal?await _input.HorizontalScrollAsync(point.Value,120*amount*sign,ct).ConfigureAwait(false)
                :await _input.MouseScrollAsync(point.Value,-120*amount*sign,ct).ConfigureAwait(false);
        }
        if(!sent)return Fail("Windows did not accept the wheel input.");
        bool moved=false;
        ObservationSnapshot? after=null;
        for(int attempt=0;attempt<2&&!moved;attempt++)
        {
            await Task.Delay(attempt==0?165:230,ct).ConfigureAwait(false);
            if(!active(await _uia.GetForegroundWindowAsync(ct).ConfigureAwait(false)))break;
            after=await _observer.ObserveWindowAsync(window,ct:ct).ConfigureAwait(false);
            if(after==null)break;
            foreach(var prev in start.Ui.Elements.Where(usable).Where(e=>e.BoundsPx.Intersects(area)))
            {
                var next=ReResolveElement(after.Ui,prev);
                if(next==null||!usable(next)||prev.Name!=next.Name)continue;
                if(position(prev) is >=0 && position(next) is >=0 && (position(next)-position(prev))*sign>.001){moved=true;break;}
                double delta=horizontal?prev.BoundsPx.X-next.BoundsPx.X:prev.BoundsPx.Y-next.BoundsPx.Y;
                if(delta*sign>3&&prev.Name.Length>0&&frame==after.Ui.Window.BoundsPx){moved=true;break;}
            }
        }
        var message=moved?$"Scrolled {direction}.":"Wheel sent. I couldn't confirm movement. The page may be at its edge.";
        string? content = screenTracker is not null ? screenTracker.FormatNestedObservation(after) : after?.CompactJson;
        return new(true,moved,false,false,false,false,message,DesktopObservationService.WrapUntrustedObservation(
            JsonSerializer.Serialize(new{direction,moved,message,content})));
    }
}
