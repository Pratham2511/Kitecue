using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Kitecue.Core;
using WButton=System.Windows.Controls.Button;
using WImage=System.Windows.Controls.Image;
using WCombo=System.Windows.Controls.ComboBox;
using Color=System.Windows.Media.Color;
using Orientation=System.Windows.Controls.Orientation;
using HorizontalAlignment=System.Windows.HorizontalAlignment;

namespace Kitecue.App;

internal sealed class ChartWindow:Window
{
    private readonly WImage _figure=new(){Stretch=Stretch.Uniform};
    private readonly WCombo _types=new(){MinWidth=116,Padding=new Thickness(8,6,8,6)};
    private readonly TextBlock _status=new(){VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis,Margin=new Thickness(12,0,6,0)};
    private readonly Action<ChartSpec> _changed;
    private ChartSpec? _spec;
    private readonly WButton _edit;
    internal ChartDrawing? Drawing {get;private set;}
    private bool _updating;

    public ChartWindow(Action<ChartSpec> changed)
    {
        _changed=changed;
        Title="Kitecue · Charts";
        FontFamily=new System.Windows.Media.FontFamily("Segoe UI Variable, Segoe UI");
        FontSize=14; Background=new SolidColorBrush(Color.FromRgb(240,245,248));
        Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("/Kitecue;component/SettingsTheme.xaml",UriKind.Relative)});
        MinWidth=560;MinHeight=380;
        Width=Math.Min(910,SystemParameters.WorkArea.Width*.85);
        Height=Math.Min(672,SystemParameters.WorkArea.Height*.83);
        WindowStartupLocation=WindowStartupLocation.CenterScreen;
        ShowActivated=false;
        var root=new DockPanel{Margin=new Thickness(14)};
        var tools=new DockPanel {Margin=new Thickness(1,0,1,12)};
        DockPanel.SetDock(tools,Dock.Top);
        tools.Children.Add(_types);
        var buttons=new StackPanel{Orientation=Orientation.Horizontal};
        DockPanel.SetDock(buttons,Dock.Right);
        tools.Children.Add(buttons);
        tools.Children.Add(_status);
        root.Children.Add(tools);
        root.Children.Add(new Border {Background=new SolidColorBrush(Color.FromRgb(251,252,253)),CornerRadius=new CornerRadius(14),Padding=new Thickness(3),Child=_figure});
        Content=root;
        WButton Add(string name,Action action,bool primary=false)
        {
            var b=new WButton{Content=name,Padding=new Thickness(13,6,13,6),Margin=new Thickness(7,0,0,0),Background=new SolidColorBrush(primary?Color.FromRgb(8,112,107):Color.FromRgb(223,232,239)),Foreground=primary?System.Windows.Media.Brushes.White:new SolidColorBrush(Color.FromRgb(25,54,68))};
            b.Click+=(_,_)=>{try{action();}catch(Exception e){_status.Text=e.Message;_status.ToolTip=e.Message;}};
            buttons.Children.Add(b);return b;
        }
        _edit=Add("Edit data",EditData);
        Add("Copy",()=>{System.Windows.Clipboard.SetImage(Drawing!.Bitmap());_status.Text="Image copied";});
        Add("Save PNG",()=>{
            var save=new Microsoft.Win32.SaveFileDialog{Filter="PNG image|*.png",FileName="Kitecue chart.png",OverwritePrompt=true,AddExtension=true};
            if(save.ShowDialog(this)!=true)return;
            Drawing!.Export(save.FileName);_status.Text="Saved · 2000 × 1240";
        },true);
        _types.SelectionChanged+=(_,_)=>{
            if(_updating||_spec==null||_types.SelectedItem is not string kind)return;
            try{Present((_spec with{Kind=kind.ToLowerInvariant()}).Validate());}
            catch(ArgumentException e){_updating=true;_types.SelectedItem=DisplayName(_spec.Kind);_updating=false;_status.Text=e.Message;_status.ToolTip=e.Message;}
        };
        System.Windows.Automation.AutomationProperties.SetName(_types,"Chart type");
    }
    private void EditData()
    {
        if (_spec is not { IsNetwork: false } current) return;
        var editor = new ChartDataEditor(current.Title,current.Labels,current.Values,current.Unit) { Owner=this, Title="Kitecue · Edit chart data" };
        if (editor.ShowDialog()!=true) return;
        if (!ReferenceEquals(current,_spec))
            throw new InvalidOperationException("The chart changed while editing. Reopen Edit data.");
        var kind = current.Kind;
        if (kind is "pie" or "donut" && (editor.Values.Any(v=>v<0) || editor.Values.Sum()<=0))
            kind="bar";
        var edited = current with { Title=string.IsNullOrWhiteSpace(editor.ChartTitle) ? "Chart" : editor.ChartTitle,
            Kind=kind, Labels=editor.Labels, Values=editor.Values, Unit=editor.Unit, Sample=false, LocalData=true };
        Present(edited.Validate());
        if(kind!=current.Kind) _status.Text="Switched to bars for these values.";
    }

    private static string DisplayName(string kind)=>char.ToUpperInvariant(kind[0])+kind[1..];
    internal void Present(ChartSpec spec)
    {
        var figure=new ChartDrawing(spec);
        _updating=true;
        try
        {
            _edit.Visibility=spec.IsNetwork?Visibility.Collapsed:Visibility.Visible;
            _figure.Source=figure.Image;Drawing=figure;_spec=spec;
            System.Windows.Automation.AutomationProperties.SetName(_figure,spec.Title+" · "+string.Join(", ",spec.Labels.Select((s,i)=>spec.IsNetwork?s:$"{s} {spec.Values[i]}")));
            _types.ItemsSource=spec.IsNetwork
                ?(spec.Links.Length>0?new[]{"Network","Star","Flow"}:new[]{"Star","Flow"})
                :new[]{"Pie","Donut","Bar","Line"};
            _types.SelectedItem=DisplayName(spec.Kind);
            _status.Text=spec.Title;_status.ToolTip=spec.Title;
            _changed(spec);
            if(WindowState==WindowState.Minimized)WindowState=WindowState.Normal;
            if(!IsVisible)Show();
            Topmost=true;
            Topmost=false;
            UpdateLayout();
        }
        finally{_updating=false;}
    }
}

public partial class App
{
    private FloatingReply? _pinnedNote;
    private ChartWindow? _charts;
    private void PresentChart(ChartSpec spec)
    {
        if(_charts==null)
        {
            _charts=new ChartWindow(s=>{if(_agent!=null)_agent.CurrentChart=s;});
            _charts.Closed+=(_,_)=>{_charts=null;};
        }
        _charts.Present(spec);
    }

    private async Task<int> CheckChartsAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var clock=new SystemClock();
        using var broker=new Kitecue.Windows.UiaBroker(clock);
        using var overlay=new OverlayManager(()=>[]);
        var capture=new Kitecue.Windows.ScreenCaptureService();
        var reducer=new SessionReducer(clock);
        var policy=new AuthorityPolicy();
        InitializeDesktopAgent(broker,capture,new Kitecue.Windows.WindowsInputController(),new Kitecue.Windows.AppDiscoveryLauncher(),overlay,policy,reducer,clock);
        var yes=CapabilityStatus.VerifiedForRole;
        var caps=new ModelCapabilityProfile("fixture","local",yes,yes,yes,yes,yes,yes,yes,"offline");
        var script=new ContentScript("draw_chart","""{"kind":"donut","title":"Where the production budget goes","unit":"USD","labels":["Filming","Editing","Sound","Graphics","Other"],"values":[4200,2600,1500,1100,600],"complete":true,"sample":true}""");
        var result=await _agent!.RunTaskAsync(script,"local",caps,"Show me a budget breakdown as a doughnut",AssistantMode.Show);
        if(!result.Verified||_charts?.IsVisible!=true||_charts.Drawing==null)return 1;
        _charts.Drawing.Export(Path.Combine(folder,"donut.png"));
        var editButton=FindEditButton(_charts);
        if (editButton is null) return 3;
        var dialogCheck=Dispatcher.InvokeAsync(() =>
        {
            var editor=_charts.OwnedWindows.OfType<ChartDataEditor>().SingleOrDefault();
            if (editor==null) return false;
            try
            {
                editor.SetTitleForTest("Weekly change");
                return editor.ApplyParsedTabularText("Label,Value\nMonday,25\nTuesday,-4") && editor.TrySaveAndClose();
            }
            finally { if(editor.IsVisible) editor.Close(); }
        },System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        editButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (!await dialogCheck || _agent.CurrentChart is not { Kind:"bar", LocalData:true, Values:[25,-4] }) return 4;
        _charts.Drawing.Export(Path.Combine(folder,"edited.png"));

        static WButton? FindEditButton(DependencyObject root)
        {
            if (root is WButton { Content:"Edit data" } button) return button;
            for (int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
                if (FindEditButton(VisualTreeHelper.GetChild(root,i)) is {} edit) return edit;
            return null;
        }
        foreach(var k in ChartSpec.Kinds.Where(k=>k!="donut"))
        {
            PresentChart(ChartSpec.Example(k));
            _charts.Drawing!.Export(Path.Combine(folder,k+".png"));
        }
        var view=_controlStrip=new CompactControlWindow{Left=-15000};
        view.Show();
        var compound=new ContentScript("draw_chart","""{"kind":"network","title":"How Kitecue acts on a voice request","labels":["Microphone","Local speech recognition","Selected AI model","Desktop tools","Window context","Verify result","Screen reply"],"layout":[0,1,2,3,6,7,11],"directed":true,"links":[{"from":0,"to":1},{"from":1,"to":2},{"from":2,"to":3},{"from":4,"to":2},{"from":3,"to":5},{"from":5,"to":6}]}""","place_note","""{"text":"Speech recognition runs locally.","size":22,"x":0.9,"y":0.15}""");
        var combined=await _agent.RunTaskAsync(compound,"local",caps,"Diagram the voice workflow and pin a note explaining where speech runs.",AssistantMode.Show);
        bool ok=combined.Verified && _pinnedNote?.IsVisible==true && _agent.CurrentChart?.Kind=="network";
        _charts.Drawing!.Export(Path.Combine(folder,"architecture.png"));
        _pinnedNote?.Close();view.Close();_charts.Close();
        return ok?0:2;
    }
}