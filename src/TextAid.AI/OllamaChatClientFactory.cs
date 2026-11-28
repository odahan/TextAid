using Microsoft.Extensions.AI;
using OD.AI;
using TextAid.Core;

namespace TextAid.AI;

/// <summary>Adapts TextAid's Ollama connections and model administration.</summary>
public sealed class OllamaChatClientFactory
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

    /// <summary>Reads running-model memory, context, and expiry through OD.AI without generating content.</summary>
    public async Task<OllamaModelState?> GetModelStateAsync(TextTransformationSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        const ConnectionCategory category = ConnectionCategory.ThisDeviceOnly;
        // The inventory is engine-wide and does not use the target's model identifier.
        ChatTarget target = CreateTarget(settings.Endpoint, "inventory:latest", settings.Timeout, category);
        await using var context = await OpenContextAsync(category, cancellationToken).ConfigureAwait(false);
        await using var administrator = await context.CreateOllamaModelAdministratorAsync(target,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var inventory = await administrator.GetInventoryAsync(cancellationToken).ConfigureAwait(false);
        string model = CanonicalModelTag(settings.Model);
        var resident = inventory.Resident.Models?
            .FirstOrDefault(entry => string.Equals(CanonicalModelTag(entry.Model), model, StringComparison.OrdinalIgnoreCase));
        return resident is null ? null : new OllamaModelState(resident.SizeBytes, resident.VramBytes,
            resident.ContextLength, resident.ExpiresAt);
    }

    /// <summary>Requests a local load through OD.AI. An unsupported preload leaves model loading to chat.</summary>
    public async Task<bool> WarmupAsync(TextTransformationSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        const ConnectionCategory category = ConnectionCategory.ThisDeviceOnly;
        ChatTarget target = CreateTarget(settings.Endpoint, CanonicalModelTag(settings.Model), settings.Timeout, category);
        await using var context = await OpenContextAsync(category, cancellationToken).ConfigureAwait(false);
        OllamaModelAdministrator administrator;
        try
        {
            administrator = await context.CreateOllamaModelAdministratorAsync(target,
                (request, _) => ValueTask.FromResult(request.Operation == OllamaModelOperation.Load),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OdAiException error) when (error.Kind == OdAiErrorKind.InvalidConfiguration)
        {
            // Some valid Ollama chat identifiers are outside the administration API's tag syntax.
            return false;
        }

        await using (administrator)
        {
            try
            {
                var result = await administrator.LoadAsync(new OllamaLoadOptions(settings.ContextSize),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (result.ObservationError == OdAiErrorKind.ModelIdentityMismatch)
                    throw new OdAiException(OdAiErrorKind.ModelIdentityMismatch, "Ollama reported a different model after loading.");
                return result.DesiredStateObserved == true;
            }
            catch (OdAiException error) when (error.Kind == OdAiErrorKind.CapabilityUnsupported)
            {
                return false;
            }
        }
    }

    private static string CanonicalModelTag(string model)
    {
        const string registry = "registry.ollama.ai/";
        const string huggingFace = "huggingface.co/";
        if (model.StartsWith(huggingFace, StringComparison.OrdinalIgnoreCase))
            model = "hf.co/" + model[huggingFace.Length..];
        if (model.StartsWith(registry, StringComparison.OrdinalIgnoreCase))
            model = model[registry.Length..];
        if (model.StartsWith("library/", StringComparison.OrdinalIgnoreCase))
            model = model["library/".Length..];
        return model.LastIndexOf(':') > model.LastIndexOf('/') ? model : model + ":latest";
    }
}
