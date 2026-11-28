using System.Net;
using OD.AI;
using TextAid.AI;
using TextAid.Core;

namespace TextAid.AI.Tests;

public sealed class OpenAiAccountTests
{
    private const string Application = "TextAid";
    private const string Reference = OpenAiAccountSession.Reference;
    private const string ExistingSession = """
        {"host_id":"urn:uuid:fixture","client_id":"fixture-client","subject":"fixture-user","access_token":"fixture-token","refresh_token":"fixture-refresh","scope":"openid chatgpt.tokens.use.direct","expires_at":4102444800}
        """;

    [Fact]
    public async Task PublishedClientRecognizesTheExistingProtectedRegistration()
    {
        var secrets = new MemoryVault();
        secrets.SetSecret(Reference, ExistingSession);
        var vault = new TextAidAccountVault(secrets, LockDirectory());
        var session = new OpenAiAccountSession(vault);

        Assert.Equal("OpenAiConnected", await session.GetStatusKeyAsync());
        Assert.Equal(ExistingSession, secrets.GetSecret(Reference));
        Assert.Equal("""{"host_id":"urn:uuid:fixture"}""", vault.Read(Application, null));
        Assert.Equal(secrets.GetSecret("openai-account-host"), vault.Read(Application, null));

        vault.Remove(Application, Reference);
        Assert.Equal("OpenAiDisconnected", await session.GetStatusKeyAsync());
        Assert.Equal("""{"host_id":"urn:uuid:fixture"}""", vault.Read(Application, null));
    }

    [Fact]
    public async Task SeparateVaultInstancesSerializeAccessAndAllowCancellation()
    {
        var secrets = new MemoryVault();
        string directory = LockDirectory();
        var first = new TextAidAccountVault(secrets, directory);
        var second = new TextAidAccountVault(secrets, directory);

        await using (await first.AcquireLeaseAsync(Application, Reference, CancellationToken.None))
        {
            using var cancellation = new CancellationTokenSource();
            Task<IAsyncDisposable> waiting = second.AcquireLeaseAsync(Application, Reference, cancellation.Token).AsTask();
            Assert.False(waiting.IsCompleted);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await using var available = await second.AcquireLeaseAsync(Application, Reference, deadline.Token);
        Assert.Throws<ArgumentException>(() => second.Read("Other app", Reference));
        Assert.Throws<ArgumentException>(() => second.Read(Application, "external-api-key"));
    }

    [Fact]
    public async Task RejectionOnlyRequestsSignInAfterThePackageDisconnectsTheSession()
    {
        var secrets = new MemoryVault();
        secrets.SetSecret(Reference, ExistingSession);
        var vault = new TextAidAccountVault(secrets, LockDirectory());
        var session = new OpenAiAccountSession(vault);
        var denied = new OdAiException(OdAiErrorKind.AccessDenied, "Private detail", HttpStatusCode.Forbidden);

        Assert.Equal("OpenAiRequestFailed", await session.GetFailureKeyAsync(denied, "OpenAiRequestFailed"));
        vault.Remove(Application, Reference);
        Assert.Equal("OpenAiReconnect", await session.GetFailureKeyAsync(denied, "OpenAiRequestFailed"));
        Assert.Equal("OpenAiStreamFailed", await session.GetFailureKeyAsync(
            new OdAiException(OdAiErrorKind.IncompleteResponse, "Private detail"), "OpenAiRequestFailed"));
    }

    [Fact]
    public async Task GeneralFactoryAcquiresAnOdAiClientWithoutOpeningTheSession()
    {
        var connection = new ConnectionDefinition("account", ConnectionCategory.External, "openai-account",
            UserConfiguration.DefaultExternalEndpoint, true, AuthenticationKind.OpenAiAccount, Reference);
        var profile = new ModelProfile("fixture", "account", "fixture-model", 0.2f, TimeSpan.FromMinutes(1),
            new Dictionary<string, object?>());
        var factory = new AiClientFactory();

        using var client = await factory.CreateAsync(connection, profile, CancellationToken.None);
        Assert.Equal(typeof(OdAi).Assembly, client.GetType().Assembly);
        Assert.Throws<OpenAiAccountException>(() =>
        {
            _ = factory.CreateAsync(connection with { Endpoint = "https://example.test/v1" }, profile, CancellationToken.None);
        });
    }

    [Fact]
    public async Task ApiKeyFactoryRejectsTheAccountReference()
    {
        var connection = new ConnectionDefinition("key", ConnectionCategory.External, "openai-compatible",
            "https://example.test/v1", true, AuthenticationKind.ApiKey, Reference);
        var profile = new ModelProfile("fixture", "key", "fixture-model", 0.2f, TimeSpan.FromMinutes(1),
            new Dictionary<string, object?>());
        var secrets = new MemoryVault();
        secrets.SetSecret(Reference, ExistingSession);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new OpenAiCompatibleChatClientFactory(secrets).CreateAsync(connection, profile, CancellationToken.None));
    }

    private static string LockDirectory() =>
        Path.Combine(Path.GetTempPath(), "TextAid.Account.Tests", Guid.NewGuid().ToString("N"));

    private sealed class MemoryVault : ISecretVault
    {
        private readonly Dictionary<string, string> values = new(StringComparer.Ordinal);

        public string? GetSecret(string reference) => values.GetValueOrDefault(reference);
        public bool TryGetSecret(string reference, out string secret) => values.TryGetValue(reference, out secret!);
        public void SetSecret(string reference, string secret) => values[reference] = secret;
        public void RemoveSecret(string reference) => values.Remove(reference);
    }
}
