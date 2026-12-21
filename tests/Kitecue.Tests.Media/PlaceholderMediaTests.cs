using Xunit;
namespace Kitecue.Tests.Media;
public sealed class PlaceholderMediaTests
{
    [Fact]
    public void ModuleMetadataPresent()
    {
        Assert.Equal("26.12.0", Kitecue.Kdenlive.KdenliveModuleInfo.SupportedVersion);
    }
}
