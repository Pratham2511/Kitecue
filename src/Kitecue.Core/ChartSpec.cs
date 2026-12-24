using System.Text.Json;


namespace Kitecue.Core;

public sealed record ChartLink(int From,int To);
public sealed record ChartSpec(string Kind,string Title,string[] Labels,double[] Values,string Unit,ChartLink[] Links,bool Sample=false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool LocalData { get; init; }
    public int[]? Layout {get;init;}
    public bool Directed {get;init;}
    public bool IsNetwork=>Kind is "star" or "network" or "flow";
    public static readonly string[] Kinds=["pie","donut","bar","line","star","network","flow"];

    public static ChartSpec Example(string kind) => kind switch
    {
        "flow"=>new(kind,"How an episode gets made",["Outline","Record","Edit","Review","Publish"],[],"",[],true),
        "network"=>new(kind,"Studio workflow",["Producer","Writer","Sound","Camera","Editor","Director"],[],"",
            [new(0,1),new(0,5),new(5,2),new(5,3),new(1,4),new(2,4),new(3,4)],true),
        "star"=>new(kind,"Studio network",["Studio","Camera A","Camera B","Sound","Editing","Storage","Playback"],[],"",[],true),
        "line"=>new(kind,"Weekly viewing time",["Mon","Tue","Wed","Thu","Fri","Sat","Sun"],[24,38,31,52,46,71,63],"hours",[],true),
        _=>new(kind,"Where the production budget goes",["Filming","Editing","Sound","Graphics","Other"],[4200,2600,1500,1100,600],"USD",[],true)
    };

    public ChartSpec Validate()
    {
        static bool Bad(string s,int max)=>string.IsNullOrWhiteSpace(s)||s.Length>max||s.Any(char.IsControl);
        if(!Kinds.Contains(Kind)||Bad(Title,80)||Unit.Length>12||Unit.Any(char.IsControl))
            throw new ArgumentException("Use a supported chart type, short title and unit.");
        if(Labels.Length is <1 or >12||Labels.Any(s=>Bad(s,48)))
            throw new ArgumentException("Use 1–12 nonempty labels of at most 48 characters.");
        if(IsNetwork)
        {
            if(Labels.Length<2 || (Kind=="flow" && Labels.Length>8))throw new ArgumentException("Use at least two nodes and no more than eight flow steps.");
            if(Layout is {Length:>0} && (Layout.Length!=Labels.Length||Layout.Any(i=>i is <0 or >15)||Layout.Distinct().Count()!=Layout.Length))
                throw new ArgumentException("Give each node a distinct spot in the 4 x 4 layout.");
            if(Kind=="network" && Links.Length==0)throw new ArgumentException("Specify connections for the network.");
            if(Links.Length>30 || Links.Any(l=>l.From==l.To||l.From<0||l.To<0||l.From>=Labels.Length||l.To>=Labels.Length))
                throw new ArgumentException("Each link must join two different existing nodes using zero-based indexes.");
        }
        else
        {
            if(Values.Length!=Labels.Length||Values.Any(x=>!double.IsFinite(x)||Math.Abs(x)>1e9))
                throw new ArgumentException("Give one finite number per label, up to one billion in magnitude.");
            if(Kind is "pie" or "donut" && (Values.Any(x=>x<0)||Values.Sum()<=0))
                throw new ArgumentException("Circular charts need nonnegative values and a positive total. Try a bar chart.");
        }
        return this;
    }

    public static ChartSpec Parse(JsonElement j)
    {
        try
        {
            string Read(string name)=>j.TryGetProperty(name,out var v)?v.GetString()?.Trim()??"":"";
            string kind=Read("kind").ToLowerInvariant() switch {"doughnut"=>"donut","nodes"=>"network",var k=>k};
            return new ChartSpec(kind,Read("title"),
                j.GetProperty("labels").EnumerateArray().Select(e=>e.GetString()?.Trim()??"").ToArray(),
                j.TryGetProperty("values",out var a)?a.EnumerateArray().Select(e=>e.GetDouble()).ToArray():[],
                Read("unit"),
                j.TryGetProperty("links",out var b)?b.EnumerateArray().Select(l=>new ChartLink(l.GetProperty("from").GetInt32(),l.GetProperty("to").GetInt32())).ToArray():[],
                j.TryGetProperty("sample",out var s)&&s.GetBoolean()){
                    Layout=j.TryGetProperty("layout",out var grid)?grid.EnumerateArray().Select(e=>e.GetInt32()).ToArray():null,
                    Directed=j.TryGetProperty("directed",out var d)&&d.GetBoolean()
                }.Validate();
        }
        catch(Exception e) when(e is KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        {throw new ArgumentException("Check the chart labels, numbers and connection indexes.");}
    }
}