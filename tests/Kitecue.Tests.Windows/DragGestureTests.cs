using Kitecue.Windows;
using Kitecue.Core;
using Xunit;

namespace Kitecue.Tests.Windows;

public sealed class DragGestureTests
{
    [Theory]
    [InlineData("complete")]
    [InlineData("focus")]
    [InlineData("cancel")]
    [InlineData("move")]
    public async Task ReleaseOnceEvenWhenInterrupted(string situation)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var points = new List<PointD>();
        int presses=0, releases=0;
        bool Move(PointD point)
        {
            points.Add(point);
            if (points.Count==4 && situation=="cancel") stop.Cancel();
            return points.Count!=4 || situation!="move";
        }
        var gesture=WindowsInputController.TraceDragAsync(new(5,20),new(170,100),
            ()=>situation!="focus" || points.Count<4, Move, ()=>++presses==1, ()=>++releases==1, stop.Token);
        if (situation=="cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>gesture);
        else Assert.Equal(situation=="complete",await gesture);
        Assert.Equal(1,presses);
        Assert.Equal(1,releases);
        Assert.Equal(new PointD(5,20),points[0]);
        Assert.Equal(situation=="complete"?13:4,points.Count);
        if (situation=="complete") Assert.Equal(new PointD(170,100),points[^1]);
    }
}
