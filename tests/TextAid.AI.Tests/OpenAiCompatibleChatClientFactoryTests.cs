using Microsoft.Extensions.AI;
using TextAid.AI;
using TextAid.Core;

namespace TextAid.AI.Tests;

public sealed class OpenAiCompatibleChatClientFactoryTests
{
    [Fact]
    public async Task Create_ApiKey_UsesTheProtectedCredential()
    {
        var vault = new MemorySecretVault();
        vault.SetSecret("external-key", "test-api-key");

        using IChatClient client = await new OpenAiCompatibleChatClientFactory(vault).CreateAsync(CreateConnection(AuthenticationKind.ApiKey, "external-key"), CreateProfile(), CancellationToken.None);

        Assert.NotNull(client);
    }

    [Fact]
    public async Task Create_ApiKey_RejectsAMissingProtectedCredential()
    {
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new OpenAiCompatibleChatClientFactory(new MemorySecretVault()).CreateAsync(CreateConnection(AuthenticationKind.ApiKey, "external-key"), CreateProfile(), CancellationToken.None));

        Assert.Contains("protected credential", error.Message);
    }

    [Fact]
    public async Task Create_NoneAuthentication_CreatesAnOpenAiCompatibleChatClient()
    {
        using IChatClient client = await new OpenAiCompatibleChatClientFactory().CreateAsync(CreateConnection(AuthenticationKind.None, null), CreateProfile(), CancellationToken.None);

        Assert.NotNull(client);
    }

    [Fact]
    public async Task Catalogue_UsesTheEnteredKeyWithoutOverwritingTheSavedKey()
    {
        await using var provider = new LoopbackProvider(
            """{"object":"list","data":[{"id":"zeta"},{"id":"alpha"}]}""", "application/json");
        var vault = new MemorySecretVault();
        vault.SetSecret("external-key", "saved-key");
        var factory = new OpenAiCompatibleChatClientFactory(vault);
        var connection = CreateConnection(AuthenticationKind.ApiKey, "external-key") with
        {
            Endpoint = provider.Endpoint + "/v1"
        };

        var models = await factory.GetModelNamesAsync(connection, "entered-key", CancellationToken.None);

        Assert.Equal(new[] { "alpha", "zeta" }, models);
        var request = await provider.Request.Task;
        Assert.Equal("/v1/models", request.Path);
        Assert.Equal("Bearer entered-key", request.Authorization);
        Assert.True(vault.TryGetSecret("external-key", out string key));
        Assert.Equal("saved-key", key);
    }

    [Fact]
    public async Task Catalogue_RejectsAnInvalidKeyInsteadOfReportingReachability()
    {
        await using var provider = new LoopbackProvider(
            """{"error":{"message":"fixture error","code":"invalid_api_key"}}""", "application/json", status: 401);
        var connection = CreateConnection(AuthenticationKind.ApiKey, "external-key") with
        {
            Endpoint = provider.Endpoint + "/v1"
        };

        var error = await Assert.ThrowsAsync<OD.AI.OdAiException>(() =>
            new OpenAiCompatibleChatClientFactory(new MemorySecretVault()).GetModelNamesAsync(connection, "fixture-key", CancellationToken.None));

        Assert.Equal(OD.AI.OdAiErrorKind.AccessDenied, error.Kind);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, error.StatusCode);
    }

    private static ConnectionDefinition CreateConnection(AuthenticationKind authentication, string? reference) =>
        new("external", ConnectionCategory.External, "openai-compatible", "https://example.test/v1", true, authentication, reference);

    private static ModelProfile CreateProfile() =>
        new("external-default", "external", "compatible-model", 0.2f, TimeSpan.FromSeconds(30), new Dictionary<string, object?>());

    private sealed class MemorySecretVault : ISecretVault
    {
        private readonly Dictionary<string, string> secrets = new(StringComparer.Ordinal);

        public void SetSecret(string reference, string secret) => secrets[reference] = secret;
        public bool TryGetSecret(string reference, out string secret) => secrets.TryGetValue(reference, out secret!);
        public void RemoveSecret(string reference) => secrets.Remove(reference);
    }
}
