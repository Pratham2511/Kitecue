using Xunit;
namespace Kitecue.Tests.Live;
public sealed class LiveOptInMarkerTests
{
    [Fact]
    [Trait("Category", "Live")]
    public void LiveOptInPlaceHolder()
    {
        Assert.True(true);
    }
}
