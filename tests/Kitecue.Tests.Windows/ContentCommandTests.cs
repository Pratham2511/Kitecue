using Kitecue.App;
using Kitecue.Core;
using Xunit;

namespace Kitecue.Tests.Windows;

public sealed class ContentCommandTests
{
    [Theory]
    [InlineData("make your text bigger",29)]
    [InlineData("increase the size of your text",29)]
    [InlineData("decrease the font size",21)]
    [InlineData("set your text to 99",64)]
    [InlineData("set your text to 8",14)]
    public void SizeCommands(string words,int size)=>Assert.Equal(size,new ReplyStyle().Change(words)?.Size);

    [Fact]
    public void PlacementDoesNotStealEditingRequests()
    {
        Assert.Equal(new ReplyStyle(25,1,0),new ReplyStyle().Change("Move your text to the top right."));
        Assert.Null(new ReplyStyle().Change("make the title text bigger in the video"));
        Assert.Null(new ReplyStyle().Change("increase the text size in Notepad"));
    }

    [Theory]
    [InlineData("Scroll down.", "down",3)]
    [InlineData("scroll left a bit","left",1)]
    [InlineData("scroll right 4 steps","right",4)]
    [InlineData("Scroll the page up by 8","up",8)]
    public void DirectScroll(string words,string dir,int amount)=>Assert.Equal((dir,amount),DesktopAgentOrchestrator.ParseScroll(words)!.Value);

    [Fact]
    public void CompoundRequestsStayWithPlanner()
    {
        Assert.Null(DesktopAgentOrchestrator.ParseScroll("scroll down and click More"));
        Assert.Equal(AssistantMode.Do,DesktopAgentOrchestrator.InferMode("Could you draw a diagram?",null));
        Assert.Equal(AssistantMode.Do,DesktopAgentOrchestrator.InferMode("Can you trim this video?",null));
    }

    [Theory]
    [InlineData("scroll","""{"direction":"sideways"}""")]
    [InlineData("scroll","""{"direction":"up","amount":0}""")]
    [InlineData("scroll","""{"direction":"down","amount":12}""")]
    [InlineData("write_document","""{"text":42}""")]
    [InlineData("edit_timeline","""{"operations":[{"op":"render"}]}""")]
    [InlineData("edit_timeline","""{"operations":[{"op":"trim","start":10,"end":2}]}""")]
    [InlineData("edit_timeline","""{"operations":[{"op":"trim","start":1,"end":5,"path":"other"}]}""")]
    public void RejectUnsafeOrInvalidArguments(string tool,string args)=>
        Assert.False(DesktopToolRegistry.ValidateArguments(tool,args,AssistantMode.Do,true).IsValid);

    [Fact]
    public void EditingRequiresDoMode()
    {
        foreach(var mode in new[]{AssistantMode.Ask,AssistantMode.Show})
        foreach(var name in new[]{"write_document","edit_timeline","scroll"})
            Assert.DoesNotContain(DesktopToolRegistry.GetToolsForMode(mode,true),t=>t.Name==name);
    }
}
