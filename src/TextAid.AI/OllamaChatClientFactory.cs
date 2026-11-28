using Microsoft.Extensions.AI;
using OD.AI;
using OllamaSharp;
using TextAid.Core;

namespace TextAid.AI;

/// <summary>Adapts TextAid's Ollama connections and model administration.</summary>
public sealed class OllamaChatClientFactory(Func<HttpClient>? createHttpClient = null)
{
    /// <summary>Acquires a client for the saved this-device connection.</summary>
    public Task<IChatClient> CreateLocalAsync(TextTransformationSettings settings, CancellationToken cancellationToken) =>
        CreateAsync(settings.Endpoint, settings.Model, settings.Timeout, ConnectionCategory.ThisDeviceOnly, cancellationToken);

    /// <summary>Acquires a client without querying the selected Ollama server.</summary>
    public async Task<IChatClient> CreateAsync(string endpoint, string model, TimeSpan timeout,
        ConnectionCategory category, CancellationToken cancellationToken)
    {
        ChatTarget target = CreateTarget(endpoint, model, timeout, category);
        await using var context = await OpenContextAsync(category, cancellationToken).ConfigureAwait(false);
        return await context.CreateChatClientAsync(target, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retrieves installed model names without generating text.</summary>
    public async Task<IReadOnlyList<string>> GetLocalModelNamesAsync(string endpoint, ConnectionCategory category,
        CancellationToken cancellationToken)
    {
        ChatTarget target = CreateTarget(endpoint, "discovery", TimeSpan.FromSeconds(100), category);
        await using var context = await OpenContextAsync(category, cancellationToken).ConfigureAwait(false);
        var models = await context.DiscoverModelsAsync(target, cancellationToken).ConfigureAwait(false);
        return models.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Checks whether the configured Ollama server is responding.</summary>
    public async Task<bool> TestConnectionAsync(string endpoint, ConnectionCategory category, CancellationToken cancellationToken)
    {
        ChatTarget target = CreateTarget(endpoint, "discovery", TimeSpan.FromSeconds(100), category);
        await using var context = await OpenContextAsync(category, cancellationToken).ConfigureAwait(false);
        try
        {
            return await context.TestConnectionAsync(target, cancellationToken).ConfigureAwait(false);
        }
        catch (OdAiException error) when (error.StatusCode is not null)
        {
            return false;
        }
    }

    /// <summary>Validates the TextAid deployment boundary before OD.AI can initiate network traffic.</summary>
    private static ChatTarget CreateTarget(string endpoint, string model, TimeSpan timeout, ConnectionCategory category)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? address) || address.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("The Ollama endpoint is invalid.");
        if (category == ConnectionCategory.ThisDeviceOnly && !UserConfiguration.IsLoopbackHost(address.Host))
            throw new InvalidOperationException("This device only requires a loopback Ollama endpoint.");
        if (category == ConnectionCategory.External)
            throw new InvalidOperationException("The Ollama connection must be local or On-premises.");
        return new ChatTarget(ChatProvider.Ollama, model) { Endpoint = address, RequestTimeout = timeout };
    }

    /// <summary>Enables private HTTP only for a connection explicitly configured as On-premises.</summary>
    private static Task<OdAiContext> OpenContextAsync(ConnectionCategory category, CancellationToken cancellationToken) =>
        OdAi.OpenAsync(new OdAiOptions
        {
            AllowPrivateHttp = category == ConnectionCategory.OnPremises,
            AllowPrivateHttpHostNames = category == ConnectionCategory.OnPremises
        }, cancellationToken);

    /// <summary>Determines whether the selected model is currently held in the Ollama server's memory.</summary>
    public async Task<bool> IsModelLoadedAsync(TextTransformationSettings settings, CancellationToken cancellationToken)
        => await GetModelStateAsync(settings, cancellationToken) is not null;

    /// <summary>Reads running-model memory, context, and expiry metadata without generating content.</summary>
    public async Task<OllamaModelState?> GetModelStateAsync(TextTransformationSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        using var timeout = new CancellationTokenSource(settings.Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        using var httpClient = CreateInferenceTransport(settings.Endpoint);
        using var client = new OllamaApiClient(httpClient, settings.Model);
        IEnumerable<OllamaSharp.Models.RunningModel> models = await client.ListRunningModelsAsync(linked.Token);
        foreach (OllamaSharp.Models.RunningModel model in models)
        {
            string? name = model.Name ?? model.ModelName;
            if (!IsSameModel(name, settings.Model)) continue;
            return new OllamaModelState(model.Size, model.SizeVram, model.ContextLength > 0 ? model.ContextLength : null, model.ExpiresAt);
        }
        return null;
    }

    /// <summary>Loads a selected model without generating visible user content.</summary>
    public async Task WarmupAsync(TextTransformationSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        using var timeout = new CancellationTokenSource(settings.Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        using var httpClient = CreateInferenceTransport(settings.Endpoint);
        using var client = new OllamaApiClient(httpClient, settings.Model);
        var request = new OllamaSharp.Models.GenerateRequest
        {
            Model = settings.Model,
            Prompt = string.Empty,
            Options = new OllamaSharp.Models.RequestOptions { NumCtx = settings.ContextSize }
        };

        await foreach (var _ in client.GenerateAsync(request, linked.Token))
        {
            // Enumerating the completion waits until Ollama has loaded the model.
        }
    }

    private static bool IsSameModel(string? loadedModel, string selectedModel)
    {
        if (string.Equals(loadedModel, selectedModel, StringComparison.OrdinalIgnoreCase)) return true;
        return string.Equals(AppendDefaultTag(loadedModel), AppendDefaultTag(selectedModel), StringComparison.OrdinalIgnoreCase);
    }

    private static string AppendDefaultTag(string? model) =>
        string.IsNullOrWhiteSpace(model) || model.Contains(':', StringComparison.Ordinal) ? model ?? string.Empty : $"{model}:latest";

    /// <summary>Lets the request cancellation token control inference deadlines instead of the HTTP default.</summary>
    private HttpClient CreateInferenceTransport(string endpoint)
    {
        HttpClient client = createHttpClient?.Invoke() ?? new HttpClient();
        client.BaseAddress = new Uri(endpoint);
        client.Timeout = Timeout.InfiniteTimeSpan;
        return client;
    }
}
