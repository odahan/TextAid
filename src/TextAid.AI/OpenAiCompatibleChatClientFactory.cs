using Microsoft.Extensions.AI;
using OD.AI;
using TextAid.Core;

namespace TextAid.AI;

/// <summary>Adapts TextAid's external connection and protected credentials to OD.AI.</summary>
public sealed class OpenAiCompatibleChatClientFactory
{
    private readonly ISecretVault secretVault;

    /// <summary>Creates the factory with the current user's protected secret store.</summary>
    public OpenAiCompatibleChatClientFactory() : this(new DpapiSecretVault()) { }

    /// <summary>Creates the factory with an explicit secret store.</summary>
    public OpenAiCompatibleChatClientFactory(ISecretVault secretVault) =>
        this.secretVault = secretVault ?? throw new ArgumentNullException(nameof(secretVault));

    /// <summary>Acquires the client for an existing external model profile.</summary>
    public async Task<IChatClient> CreateAsync(ConnectionDefinition connection, ModelProfile profile, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var (target, resolver) = PrepareTarget(connection, profile.Model,
            MafTextTransformationService.GetExternalTimeout(profile.Timeout), null);
        await using var context = await OdAi.OpenAsync(new OdAiOptions { CredentialResolver = resolver }, cancellationToken)
            .ConfigureAwait(false);
        return await context.CreateChatClientAsync(target, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Validates access to the catalogue without persisting a newly entered key.</summary>
    public async Task<IReadOnlyList<string>> GetModelNamesAsync(ConnectionDefinition connection, string? suppliedApiKey,
        CancellationToken cancellationToken)
    {
        var (target, resolver) = PrepareTarget(connection, "discovery",
            MafTextTransformationService.GetExternalTimeout(TimeSpan.Zero), suppliedApiKey);
        await using var context = await OdAi.OpenAsync(new OdAiOptions { CredentialResolver = resolver }, cancellationToken)
            .ConfigureAwait(false);
        var models = await context.DiscoverModelsAsync(target, cancellationToken).ConfigureAwait(false);
        return models.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Maps the configured endpoint, keeping the resolved key scoped to this connection.</summary>
    private (ChatTarget Target, OdAiCredentialResolver? Resolver) PrepareTarget(
        ConnectionDefinition connection, string model, TimeSpan timeout, string? suppliedApiKey)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (!Uri.TryCreate(connection.Endpoint, UriKind.Absolute, out Uri? endpoint) || endpoint.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("The External endpoint is invalid.");
        if (endpoint.Scheme != Uri.UriSchemeHttps && !UserConfiguration.IsLoopbackHost(endpoint.Host))
            throw new InvalidOperationException("External endpoints outside this device require HTTPS.");

        ChatProvider provider = endpoint.IdnHost.TrimEnd('.').Equals("api.openai.com", StringComparison.OrdinalIgnoreCase)
            ? ChatProvider.OpenAi : ChatProvider.OpenAiCompatible;
        var target = new ChatTarget(provider, model) { Endpoint = endpoint, RequestTimeout = timeout };
        if (connection.Authentication == AuthenticationKind.None) return (target, null);
        if (connection.Authentication != AuthenticationKind.ApiKey)
            throw new NotSupportedException("External connections require None or a protected DPAPI credential.");

        string? reference = connection.SecretReference;
        if (reference?.StartsWith("openai-account-", StringComparison.OrdinalIgnoreCase) == true)
            throw new InvalidOperationException("Account sessions cannot be used as API keys.");
        if (string.IsNullOrWhiteSpace(reference))
            throw new InvalidOperationException("The External protected credential is not available.");

        string key = suppliedApiKey ?? string.Empty;
        if (string.IsNullOrWhiteSpace(key) && !secretVault.TryGetSecret(reference, out key))
            throw new InvalidOperationException("The External protected credential is not available.");
        var credential = new OdAiCredential(OdAiCredentialKind.ApiKey, key);
        return (target with { Authentication = ChatAuthentication.ApiKey, CredentialReference = reference },
            (requested, _) => ValueTask.FromResult<OdAiCredential?>(requested == reference ? credential : null));
    }
}
