using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Kitecue.Windows;
using Color = System.Windows.Media.Color;

namespace Kitecue.App;

internal sealed record ReplyStyle(int Size = 25, double X = .5, double Y = .84)
{
    internal static string Clean(string text) => Regex.Replace(text.Trim().ToLowerInvariant(),@"^(?:(?:hey )?(?:kitecue|kite cue|kite cube)[, ]+)?(?:please |can you |could you )?","").TrimEnd('?', '.', '!', ' ');
    internal ReplyStyle? Change(string command)
    {
        var s = Clean(command);
        const string obj = @"(?:(?:your|the|that|this) )?(?:(?:on[- ]screen|overlay|reply|response|caption|answer|display) )?(?:text|captions?|subtitles?|reply|response|font|answer|writing)(?: size)?";
        var m = Regex.Match(s,@"^(?:set |change |make )?"+obj+@" (?:size )?(?:to )?(\d{1,3})(?: pixels?| px| points?)?$");
        if(m.Success)return this with {Size = Math.Clamp(int.Parse(m.Groups[1].Value),14,64)};
        if (Regex.IsMatch(s,@"^(?:(?:increase|enlarge) (?:the size of )?"+obj+"|(?:make )?"+obj+@" (?:a (?:bit|little) )?(?:bigger|larger)|bigger text)$"))return this with {Size=Math.Min(64,Size+4)};
        if (Regex.IsMatch(s,@"^(?:(?:decrease|reduce|shrink) (?:the size of )?"+obj+"|(?:make )?"+obj+@" (?:a (?:bit|little) )?smaller|smaller text)$"))return this with {Size=Math.Max(14,Size-4)};
        if (s is "reset captions" or "reset your text" or "reset overlay text") return new();
        m=Regex.Match(s,@"^(?:(?:move|show|place|put) )?"+obj+@" (?:to |at |in |on )?(?:the )?(top|bottom|center|centre|middle|left|right)(?: (left|right|center|centre))?(?: corner| of the screen)?$");
        if(!m.Success)return null;
        string where=m.Groups[1].Value+" "+m.Groups[2].Value;
        return this with {X=where.Contains("left")?0:where.Contains("right")?1:.5,Y=where.Contains("top")?0:where.Contains("bottom")?1:.5};
    }
}

internal sealed class FloatingReply : Window
{
    private static readonly string FileName = Path.Combine(SettingsStore.DataDirectory,"reply-layout.json");
    private readonly TextBlock _line = new() { Foreground=System.Windows.Media.Brushes.White, TextWrapping=TextWrapping.Wrap, FontWeight=FontWeights.SemiBold, TextAlignment=TextAlignment.Center, TextTrimming=TextTrimming.CharacterEllipsis };
    private readonly TextBlock _heard = new() { Foreground=new SolidColorBrush(Color.FromRgb(172,247,233)), TextWrapping=TextWrapping.Wrap, TextAlignment=TextAlignment.Center, MaxHeight=60, TextTrimming=TextTrimming.CharacterEllipsis };
    private readonly DispatcherTimer _expiry = new();
    private readonly CompactControlWindow _strip;
    private ReplyStyle _style = new();
    private bool _closed;
    private string _last = "";
    private bool _persistent;
    private Rect _area;
    internal FloatingReply(CompactControlWindow strip)
    {
        _strip=strip;
        try { var v=JsonSerializer.Deserialize<ReplyStyle>(File.ReadAllText(FileName));
            if(v is { Size: >=14 and <=64, X: >=0 and <=1, Y: >=0 and <=1 }) _style=v; }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException) {}
        Title="Kitecue captions";
        WindowStyle=WindowStyle.None; AllowsTransparency=true; ShowActivated=false;
        ShowInTaskbar=false; Topmost=true; Focusable=false; IsHitTestVisible=false;
        Background=System.Windows.Media.Brushes.Transparent;
        ResizeMode=ResizeMode.NoResize; SizeToContent=SizeToContent.WidthAndHeight;
        FontFamily=new System.Windows.Media.FontFamily("Segoe UI Variable Display, Segoe UI");
        var panel=new StackPanel { Children={_heard,_line} };
        System.Windows.Automation.AutomationProperties.SetLiveSetting(_line,System.Windows.Automation.AutomationLiveSetting.Polite);
        Content=new Border {Child=panel,Padding=new Thickness(23,11,23,14),Margin=new Thickness(10),CornerRadius=new CornerRadius(22),
            Background=new LinearGradientBrush(Color.FromArgb(222,24,32,56),Color.FromArgb(213,13,17,34),80),
            BorderThickness=new Thickness(1),BorderBrush=new SolidColorBrush(Color.FromArgb(72,200,229,255)),
            Effect=new System.Windows.Media.Effects.DropShadowEffect{BlurRadius=16,ShadowDepth=3,Opacity=.32}};
        SourceInitialized+=(_,_)=>{
            var h=new WindowInteropHelper(this).Handle;
            MonitorHelpers.ApplyNonActivatingStyles(h,true);
            MonitorHelpers.ExcludeWindowFromCapture(h);
        };
        _expiry.Tick+=(_,_)=>Dismiss();
        Closed+=(_,_)=>{_closed=true; _expiry.Stop();};
        SizeChanged+=(_,_)=>Place();
    }
    private void Place()
    {
        if (_closed || _area.Width<1) return;
        Left=_area.Left+Math.Max(0,_area.Width-ActualWidth)*_style.X;
        Top=_area.Top+Math.Max(0,_area.Height-ActualHeight)*_style.Y;
        if (new Rect(Left,Top,ActualWidth,ActualHeight).IntersectsWith(new Rect(_strip.Left,_strip.Top,_strip.ActualWidth,_strip.ActualHeight)))
            Top=_strip.Top < _area.Top+_area.Height/2 ? Math.Min(_area.Bottom-ActualHeight,_strip.Top+_strip.ActualHeight) : Math.Max(_area.Top,_strip.Top-ActualHeight);
    }
    internal void Pin(string text,double x,double y,int size)
    {
        _style=new ReplyStyle(Math.Clamp(size,14,64),Math.Clamp(x,0,1),Math.Clamp(y,0,1));
        Present(text,null,true);
    }
    internal void Reposition()
    {
        if(!IsVisible || _closed)return;
        var a=System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(_strip).Handle).WorkingArea;
        var dpi=VisualTreeHelper.GetDpi(_strip);
        _area=new Rect(a.Left/dpi.DpiScaleX,a.Top/dpi.DpiScaleY,a.Width/dpi.DpiScaleX,a.Height/dpi.DpiScaleY);
        Place();
    }
    internal void Dismiss(){_expiry.Stop(); if(!_closed && IsVisible) Hide();}
    internal void Present(string message,string? heard=null,bool persist=false)
    {
        if(_closed||!_strip.IsVisible)return;
        if(string.IsNullOrWhiteSpace(message)){Dismiss();return;}
        _last=message; _persistent=persist;
        var a=System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(_strip).Handle).WorkingArea;
        var dpi=VisualTreeHelper.GetDpi(_strip);
        _area=new Rect(a.Left/dpi.DpiScaleX,a.Top/dpi.DpiScaleY,a.Width/dpi.DpiScaleX,a.Height/dpi.DpiScaleY);
        _line.MaxWidth=Math.Max(80, Math.Min(_area.Width*.86,Math.Max(600,_style.Size*31)));
        _line.MaxHeight=_area.Height*.53;
        _line.FontSize=_style.Size;
        _line.Text=message;
        _heard.Text=heard;
        _heard.Visibility=string.IsNullOrWhiteSpace(heard)?Visibility.Collapsed:Visibility.Visible;
        _heard.FontSize=Math.Clamp(_style.Size*.66,14,24);
        _heard.MaxWidth=_line.MaxWidth;
        _expiry.Stop();
        if(!IsVisible)
        {
            Left=_area.Left; Top=_area.Top; Show();
            if(SystemParameters.ClientAreaAnimation)BeginAnimation(OpacityProperty,new DoubleAnimation(.15,1,TimeSpan.FromMilliseconds(135)));
        }
        UpdateLayout();Place();
        if(!persist){_expiry.Interval=TimeSpan.FromSeconds(Math.Clamp(7+message.Length/13,8,75));_expiry.Start();}
    }
    internal bool TryCommand(string command,bool save=true)
    {
        if(ReplyStyle.Clean(command) is "show captions" or "show your text" or "show the last reply")
        {
            Present(_last.Length==0?"Your replies appear here.":_last,_heard.Text,false);
            return true;
        }
        if(ReplyStyle.Clean(command) is "hide captions" or "hide your text" or "dismiss reply"){Dismiss();return true;}
        var v=_style.Change(command);
        if(v==null)return false;
        _style=v;
        if(save)try {Directory.CreateDirectory(SettingsStore.DataDirectory);File.WriteAllText(FileName,JsonSerializer.Serialize(v));}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException){}
        Present(string.IsNullOrWhiteSpace(_last)?"Your replies appear here.":_last,_heard.Text,_persistent && IsVisible);
        return true;
    }
}
