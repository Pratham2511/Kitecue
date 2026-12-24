using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Kitecue.Core;
using Brush=System.Windows.Media.Brush;
using Pen=System.Windows.Media.Pen;
using Point=System.Windows.Point;
using Color=System.Windows.Media.Color;
using FontFamily=System.Windows.Media.FontFamily;

namespace Kitecue.App;

internal sealed class ChartDrawing
{
    private const string Ink="#172B3C",Muted="#566A79",Teal="#087F78",Grid="#DDE5E8";
    private static readonly string[] Palette=[Teal,"#527CD2","#F2A552","#A36CC2","#E06565","#5BB6C1","#6A9644","#BD608A","#917255","#D4B33D","#7747A1","#526478"];
    private readonly ChartSpec data;
    private readonly DrawingGroup group=new();
    private readonly DrawingContext g;
    public DrawingImage Image{get;}
    private static SolidColorBrush Paint(string hex)=>new((Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
    private static Point Polar(double cx,double cy,double r,double a)=>new(cx+r*Math.Cos(a),cy+r*Math.Sin(a));
    private static string Num(double v)=>v.ToString(Math.Abs(v) is >0 and <.001 or >=10000000?"0.##E+0":"#,0.###",CultureInfo.InvariantCulture);
    private void Text(string s,double x,double y,double size,string color=Ink,double max=880,TextAlignment align=TextAlignment.Left,bool bold=false,int lines=1)
    {
        var t=new FormattedText(s,CultureInfo.InvariantCulture,System.Windows.FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"),FontStyles.Normal,bold?FontWeights.SemiBold:FontWeights.Normal,FontStretches.Normal),
            size,Paint(color),1){MaxTextWidth=Math.Max(max,1),MaxLineCount=lines,Trimming=TextTrimming.CharacterEllipsis,TextAlignment=align};
        g.DrawText(t,new Point(x-(align==TextAlignment.Center?max/2:align==TextAlignment.Right?max:0),y-t.Height/2));
    }
    private void Line(Point a,Point b,string color=Grid,double width=1)=>g.DrawLine(new Pen(Paint(color),width),a,b);
    public ChartDrawing(ChartSpec spec)
    {
        data=spec.Validate();
        g=group.Open();
        g.DrawRectangle(Paint("#FBFCFD"),null,new Rect(0,0,1000,620));
        g.DrawRoundedRectangle(Paint(Teal),null,new Rect(49,39,24,6),3,3);
        var kind=data.Kind switch{"donut"=>"DOUGHNUT","flow"=>"FLOWCHART","star"=>"STAR NETWORK","network"=>"NODE DIAGRAM",_=>data.Kind.ToUpperInvariant()+" CHART"};
        Text(kind,85,42,15,Teal,350,bold:true);
        if(data.Sample)Text("SAMPLE DATA",949,42,14,Muted,200,TextAlignment.Right,true);
        Text(data.Title,48,94,data.Title.Length>45?29:36,Ink,902,bold:true,lines:2);
        Line(new(50,143),new(950,143));
        if(data.IsNetwork)Network();
        else if(data.Kind is "pie" or "donut")Circle();
        else Plot();
        g.Close();group.Freeze();
        Image=new DrawingImage(group); Image.Freeze();
    }

    private void Circle()
    {
        var total=data.Values.Sum();
        var start=-Math.PI/2;
        const double r=185;
        var center=new Point(265,375);
        for(int i=0;i<data.Values.Length;i++)
        {
            double part=data.Values[i]/total, angle=2*Math.PI*part;
            if(part<=0)continue;
            var fill=Paint(Palette[i]);
            if(part>=1)g.DrawEllipse(fill,null,center,r,r);
            else
            {
                var slice=new StreamGeometry();
                using(var c=slice.Open())
                {
                    c.BeginFigure(center,true,true);
                    c.LineTo(Polar(center.X,center.Y,r,start),true,false);
                    c.ArcTo(Polar(center.X,center.Y,r,start+angle),new System.Windows.Size(r,r),0,part>.5,SweepDirection.Clockwise,true,false);
                }
                g.DrawGeometry(fill,new Pen(Paint("#FBFCFD"),3),slice);
            }
            start+=angle;
        }
        if(data.Kind=="donut")
        {
            g.DrawEllipse(Paint("#FBFCFD"),null,center,117,117);
            Text(Num(total),265,363,Num(total).Length>9?23:37,Ink,220,TextAlignment.Center,true);
            Text(string.IsNullOrEmpty(data.Unit)?"Total":"Total · "+data.Unit,265,404,16,Muted,205,TextAlignment.Center);
        }
        int n=data.Labels.Length;
        double step=Math.Min(61,360d/n);
        double y=374-(n-1)*step/2;
        Text("CATEGORY",536,y-step/2-17,13,Muted,160,bold:true);
        Text(string.IsNullOrWhiteSpace(data.Unit)?"VALUE":data.Unit,829,y-step/2-17,13,Muted,155,TextAlignment.Right,true);
        Text("SHARE",944,y-step/2-17,13,Muted,90,TextAlignment.Right,true);
        for(int i=0;i<n;i++,y+=step)
        {
            Line(new(512,y-step/2),new(948,y-step/2));
            g.DrawEllipse(Paint(Palette[i]),null,new Point(518,y),6,6);
            Text(data.Labels[i],536,y,17,Ink,172,lines:step>48?2:1);
            Text(Num(data.Values[i]),829,y,16,Ink,116,TextAlignment.Right,true);
            Text((100*data.Values[i]/total).ToString("0.#",CultureInfo.InvariantCulture)+"%",944,y,17,Muted,96,TextAlignment.Right);
        }
    }

    private void Plot()
    {
        int n=data.Values.Length;
        double min=Math.Min(0,data.Values.Min()),max=Math.Max(0,data.Values.Max());
        double raw=(max-min)/5;
        if(raw<1e-250)raw=1;
        double scale=Math.Pow(10,Math.Floor(Math.Log10(raw)));
        var step=new[]{1d,2,2.5,5,10}.First(x=>x>=raw/scale)*scale;
        min=Math.Floor(min/step)*step;max=Math.Ceiling(max/step)*step;
        if(max==min)max+=step;
        double Y(double value)=>521-306*(value-min)/(max-min);
        var w=812d/n;
        double X(int i)=>128+(i+.5)*w;
        Text(data.Unit,126,174,16,Muted,360,bold:true);
        for(int i=0;i<=Math.Round((max-min)/step);i++)
        {
            double v=min+i*step;
            Line(new(126,Y(v)),new(942,Y(v)),Math.Abs(v)<step*.01?"#A9BAC6":Grid);
            Text(Num(v),109,Y(v),14,Muted,100,TextAlignment.Right);
        }
        bool line=data.Kind=="line";
        if(line&&n>1)
        {
            var area=new StreamGeometry();
            using(var c=area.Open())
            {
                c.BeginFigure(new(X(0),Y(0)),true,true);
                for(int i=0;i<n;i++)c.LineTo(new(X(i),Y(data.Values[i])),false,false);
                c.LineTo(new(X(n-1),Y(0)),false,false);
            }
            g.DrawGeometry(new LinearGradientBrush(Color.FromArgb(50,11,154,142),Color.FromArgb(2,11,154,142),90),null,area);
            for(int i=1;i<n;i++)Line(new(X(i-1),Y(data.Values[i-1])),new(X(i),Y(data.Values[i])),Teal,4);
        }
        for(int i=0;i<n;i++)
        {
            double value=data.Values[i],x=X(i),y=Y(value),bw=Math.Min(90,w*.6);
            if(line)g.DrawEllipse(Paint("#FFFFFF"),new Pen(Paint(Teal),4),new Point(x,y),6,6);
            else g.DrawRoundedRectangle(Paint(value<0?"#CF5354":Teal),null,new Rect(x-bw/2,Math.Min(y,Y(0)),bw,Math.Max(1,Math.Abs(y-Y(0)))),4,4);
            Text(Num(value),x,y+(value<0?19:-22),n>8?14:17,Ink,w-2,TextAlignment.Center,true);
            Text(data.Labels[i],x,571,n>8?13:16,Muted,w-3,TextAlignment.Center,lines:2);
        }
    }

    private void Network()
    {
        int n=data.Labels.Length;
        var nodes=new Point[n];
        var links=data.Links;
        if(data.Kind=="flow")
        {
            int cols=n<=4?n:(n+1)/2;
            for(int i=0;i<n;i++)nodes[i]=new(500+(i<cols?i-(cols-1)/2d:(cols-1)/2d-(i-cols))*220,n<=4?368:i<cols?269:467);
            links=Enumerable.Range(1,n-1).Select(i=>new ChartLink(i-1,i)).ToArray();
        }
        else if(data.Kind=="network" && data.Layout is { Length:>0 } cells)
        {
            int minRow=cells.Min(i=>i/4), maxRow=cells.Max(i=>i/4);
            int minCol=cells.Min(i=>i%4), maxCol=cells.Max(i=>i%4);
            for(int i=0;i<n;i++)
                nodes[i]=new Point(500+(cells[i]%4-(minCol+maxCol)/2d)*226,375+(cells[i]/4-(minRow+maxRow)/2d)*112);
        }
        else
        {
            int first=data.Kind=="star"?1:0;
            nodes[0]=new Point(500,372);
            for(int i=first;i<n;i++)
            {
                double a=2*Math.PI*(i-first)/(n-first)-Math.PI/2;
                nodes[i]=new Point(500+346*Math.Cos(a),372+176*Math.Sin(a));
            }
            if(first==1)links=Enumerable.Range(1,n-1).Select(i=>new ChartLink(0,i)).ToArray();
        }
        double width=n>=10?140:174;
        foreach(var l in links)
        {
            var a=nodes[l.From];var b=nodes[l.To];
            Line(a,b,"#83ABA9",2.5);
            if(data.Kind=="flow" || data.Directed)
            {
                var d=b-a;d.Normalize();
                var margin=Math.Min(width/2/Math.Abs(d.X),32/Math.Abs(d.Y));
                var p=b-d*(margin+2);
                var side=new Vector(-d.Y,d.X);
                Line(p-d*11+side*6,p,Teal,3);Line(p-d*11-side*6,p,Teal,3);
            }
        }
        for(int i=0;i<n;i++)
        {
            var p=nodes[i];
            bool head=i==0;
            g.DrawRoundedRectangle(Paint(head?Teal:"#E4F2F1"),new Pen(Paint(head?Teal:"#AFD4D1"),1.5),new Rect(p.X-width/2,p.Y-32,width,64),15,15);
            Text(data.Labels[i],p.X,p.Y,n>=10?15:17,head?"#FFFFFF":Ink,width-16,TextAlignment.Center,true,2);
        }
    }
    public RenderTargetBitmap Bitmap(int scale=2)
    {
        var v=new DrawingVisual();
        using(var c=v.RenderOpen())c.DrawDrawing(group);
        var bmp=new RenderTargetBitmap(1000*scale,620*scale,96*scale,96*scale,PixelFormats.Pbgra32);
        bmp.Render(v);bmp.Freeze();return bmp;
    }
    internal void Export(string path,int scale=2)
    {
        var enc=new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(Bitmap(scale)));
        using var file=File.Create(path);enc.Save(file);
    }
}