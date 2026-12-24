using Kitecue.Core;
using Xunit;

namespace Kitecue.Tests.Unit;

public sealed class GraphicalOutputTests
{
    [Theory]
    [InlineData("pie")]
    [InlineData("donut")]
    [InlineData("line")]
    [InlineData("bar")]
    [InlineData("star")]
    [InlineData("network")]
    [InlineData("flow")]
    public void LocalExamplesAreLabeled(string kind)
    {
        var chart=ChartSpec.Example(kind).Validate();
        Assert.True(chart.Sample);
        Assert.Equal(kind,chart.Kind);
    }

    [Theory]
    [InlineData("""{"kind":"line","title":"Rainfall","labels":["June","July"],"values":[2]}""")]
    [InlineData("""{"kind":"pie","title":"People","labels":["A","B"],"values":[3,-2]}""")]
    [InlineData("""{"kind":"donut","title":"People","labels":["A","B"],"values":[0,0]}""")]
    [InlineData("""{"kind":"network","title":"Office","labels":["A","B"],"links":[{"from":0,"to":2}]}""")]
    [InlineData("""{"kind":"network","title":"Office","labels":["A","B"],"links":[{"from":0,"to":1}],"layout":[1,1]}""")]
    [InlineData("""{"kind":"bar","title":"Rainfall","labels":["May","June"],"values":[2,3],"file":"outside.png"}""")]
    public void RejectInvalidAndUnsafeData(string args)
        =>Assert.False(DesktopToolRegistry.ValidateArguments("draw_chart",args,AssistantMode.Do,true).IsValid);

    [Theory]
    [InlineData(AssistantMode.Ask)]
    [InlineData(AssistantMode.Do)]
    [InlineData(AssistantMode.Show)]
    public void ChartAndNoteToolsWorkWithoutScreenVision(AssistantMode mode)
    {
        var tools=DesktopToolRegistry.GetToolsForMode(mode,false);
        Assert.Contains(tools,t=>t.Name=="draw_chart");
        Assert.Contains(tools,t=>t.Name=="place_note");
        Assert.True(DesktopToolRegistry.ValidateArguments("draw_chart","""{"kind":"bar","title":"Balance","labels":["Apr","May"],"values":[-15,40]}""",mode,false).IsValid);
        Assert.False(DesktopToolRegistry.ValidateArguments("place_note","""{"text":"hello","size":400}""",mode,false).IsValid);
    }
}