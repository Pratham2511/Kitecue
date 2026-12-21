using Xunit;
namespace Kitecue.Tests.Contracts;
public sealed class PlaceholderContractTests
{
    [Fact]
    public void RegistryConstantsPresent()
    {
        Assert.Equal("openrouter", Kitecue.Providers.ProviderRegistry.OpenRouterId);
        Assert.Equal("bedrock-mantle", Kitecue.Providers.ProviderRegistry.BedrockMantleId);
    }
}
