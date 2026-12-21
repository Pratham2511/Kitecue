using System.IO;
using Xunit;
namespace Kitecue.Tests.Windows;
public sealed class PlaceholderWindowsTests
{
    [Fact]
    [Trait("Category", "WindowsUI")]
    public void DpapiRoundTripSmoke()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "kitecue_dpapi_" + Guid.NewGuid().ToString("N")[..6]);
        try
        {
            var store = new Kitecue.Windows.DpapiCredentialStore(tmp);
            store.SaveSecret("test_key", "fake-secret-value");
            Assert.Equal("fake-secret-value", store.ReadSecret("test_key"));
            Assert.True(store.DeleteSecret("test_key"));
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }
}
