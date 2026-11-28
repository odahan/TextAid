using Microsoft.Extensions.AI;
using TextAid.Core;

namespace TextAid.AI;

/// <summary>Creates provider clients from resolved connection and model-profile definitions.</summary>
public sealed class AiClientFactory
{
    private readonly OllamaChatClientFactory ollamaFactory = new();
    private readonly OpenAiCompatibleChatClientFactory externalFactory = new();

    /// <summary>Creates a client for a validated, resolved connection.</summary>
    public Task<IChatClient> CreateAsync(ConnectionDefinition connection, ModelProfile profile,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(profile);
        cancellationToken.ThrowIfCancellationRequested();

        if (connection.Provider.Equals("ollama", StringComparison.OrdinalIgnoreCase))
            return ollamaFactory.CreateAsync(connection.Endpoint, profile.Model, profile.Timeout, connection.Category, cancellationToken);
        if (connection.Provider.Equals("openai-compatible", StringComparison.OrdinalIgnoreCase))
            return externalFactory.CreateAsync(connection, profile, cancellationToken);
        if (connection.Provider == "openai-account")
        {
            if (profile.ProviderOptions.Count > 0) throw new OpenAiAccountException("OpenAiUnsupportedOptions");
            if (connection.Category != ConnectionCategory.External || connection.Endpoint != UserConfiguration.DefaultExternalEndpoint ||
                connection.Authentication != AuthenticationKind.OpenAiAccount || connection.SecretReference != "openai-account-session")
                throw new OpenAiAccountException("OpenAiReconnect");
            return Task.FromResult<IChatClient>(new OpenAiAccountChatClient(
                new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan },
                OpenAiAccountSession.Create(connection.SecretReference), profile.Model));
        }

        throw new NotSupportedException($"The '{connection.Provider}' provider is not supported.");
    }
}
