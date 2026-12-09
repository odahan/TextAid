using TextAid.AI;
using TextAid.Core;

namespace TextAid.AI.Tests;

public sealed class OllamaChatClientFactoryTests
{
    [Theory]
    [InlineData("relative/path", ConnectionCategory.ThisDeviceOnly, "The Ollama endpoint is invalid.")]
    [InlineData("ftp://127.0.0.1", ConnectionCategory.OnPremises, "The Ollama endpoint is invalid.")]
    [InlineData("http://192.0.2.1:11434", ConnectionCategory.ThisDeviceOnly, "This device only requires a loopback Ollama endpoint.")]
    [InlineData("http://127.0.0.1:11434", ConnectionCategory.External, "The Ollama connection must be local or On-premises.")]
    public async Task CreateAsync_RejectsInvalidEndpointsAndDeploymentCategories(
        string endpoint, ConnectionCategory category, string expectedMessage)
    {
        var factory = new OllamaChatClientFactory();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            factory.CreateAsync(endpoint, "test-model", TimeSpan.FromSeconds(5), category, CancellationToken.None));

        Assert.Equal(expectedMessage, error.Message);
    }

    [Fact]
    public async Task GetLocalModelNamesAsync_ReturnsSortedDistinctNames()
    {
        await using var provider = new LoopbackProvider(new LoopbackProvider.Reply(
            """{"models":[{"name":"zeta:latest","model":"zeta:latest"},{"name":"alpha:latest","model":"alpha:latest"},{"name":"ALPHA:latest","model":"ALPHA:latest"}]}"""));
        var factory = new OllamaChatClientFactory();

        var names = await factory.GetLocalModelNamesAsync(
            provider.Endpoint, ConnectionCategory.ThisDeviceOnly, CancellationToken.None);

        Assert.Equal(new[] { "alpha:latest", "zeta:latest" }, names, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("/api/tags", Assert.Single(provider.Requests).Path);
    }

    [Theory]
    [InlineData(200, true)]
    [InlineData(503, false)]
    public async Task TestConnectionAsync_ReportsServerAvailability(int status, bool expected)
    {
        await using var provider = new LoopbackProvider("""{"models":[]}""", "application/json", status: status);
        var factory = new OllamaChatClientFactory();

        bool available = await factory.TestConnectionAsync(
            provider.Endpoint, ConnectionCategory.ThisDeviceOnly, CancellationToken.None);

        Assert.Equal(expected, available);
        Assert.Single(provider.Requests);
    }
}
