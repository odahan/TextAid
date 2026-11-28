using Microsoft.Extensions.AI;
using OD.AI;
using TextAid.Core;

namespace TextAid.AI;

/// <summary>Adapts the published OD.AI account provider to the existing TextAid connection.</summary>
public sealed class OpenAiAccountSession
{
    /// <summary>Identifies the existing protected TextAid account registration.</summary>
    public const string Reference = "openai-account-session";

    private readonly OdAiOptions options;

    /// <summary>Uses the current Windows user's TextAid account store.</summary>
    public OpenAiAccountSession() : this(new TextAidAccountVault()) { }

    /// <summary>Uses a host vault with the same TextAid registration identity.</summary>
    public OpenAiAccountSession(IChatGptAccountVault vault) =>
        options = new OdAiOptions { IsAppOpenSource = true, ChatGptAccount = new("TextAid", vault) };

    /// <summary>Reads the local authorization status without contacting the provider.</summary>
    public async Task<string> GetStatusKeyAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await OdAi.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        return StatusKey(await context.GetChatGptAccountStatusAsync(Reference, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Starts explicit authorization and returns the current status resource key.</summary>
    public async Task<string> SignInAsync(CancellationToken cancellationToken)
    {
        await using var context = await OdAi.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        return StatusKey(await context.SignInWithChatGptAsync(Reference, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Signs out locally and reports whether remote revocation was confirmed.</summary>
    public async Task<bool> SignOutAsync(CancellationToken cancellationToken)
    {
        await using var context = await OdAi.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        return await context.SignOutOfChatGptAsync(Reference, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists the models offered to the selected TextAid registration.</summary>
    public async Task<IReadOnlyList<OpenAiAccountModel>> GetModelsAsync(CancellationToken cancellationToken)
    {
        await using var context = await OdAi.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        var catalogue = await context.GetModelCatalogueAsync(Target("discovery", TimeSpan.FromMinutes(2)), cancellationToken)
            .ConfigureAwait(false);
        return catalogue.Models.Select(model => new OpenAiAccountModel(model,
            catalogue.DisplayNames?.GetValueOrDefault(model) ?? model)).ToArray();
    }

    /// <summary>Acquires a standard MAF-compatible client without performing inference.</summary>
    internal async Task<IChatClient> CreateClientAsync(ModelProfile profile, CancellationToken cancellationToken)
    {
        await using var context = await OdAi.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        return await context.CreateChatClientAsync(Target(profile.Model, profile.Timeout), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Maps an account failure without exposing provider messages or protected values.</summary>
    public async Task<string> GetFailureKeyAsync(OdAiException error, string fallback, CancellationToken cancellationToken = default)
    {
        if (error.Kind is OdAiErrorKind.AccessDenied or OdAiErrorKind.CredentialUnavailable)
        {
            try
            {
                string status = await GetStatusKeyAsync(cancellationToken).ConfigureAwait(false);
                return status switch
                {
                    "OpenAiDisconnected" => "OpenAiReconnect",
                    "OpenAiPermissionMissing" => status,
                    _ => fallback
                };
            }
            catch (OdAiException) { return "OpenAiStorageFailed"; }
        }

        return error.Kind switch
        {
            OdAiErrorKind.RateLimited or OdAiErrorKind.QuotaExceeded => "OpenAiQuotaFailed",
            OdAiErrorKind.ModelNotFound => "OpenAiChooseModel",
            OdAiErrorKind.InvalidConfiguration => "OpenAiUnsupportedOptions",
            OdAiErrorKind.IncompleteResponse or OdAiErrorKind.InvalidResponse => "OpenAiStreamFailed",
            _ => fallback
        };
    }

    private static ChatTarget Target(string model, TimeSpan timeout) => new(ChatProvider.ChatGptAccount, model)
    {
        Authentication = ChatAuthentication.AccountSession,
        CredentialReference = Reference,
        RequestTimeout = timeout
    };

    private static string StatusKey(ChatGptAccountStatus status) => status switch
    {
        ChatGptAccountStatus.Authorized => "OpenAiConnected",
        ChatGptAccountStatus.PermissionRequired => "OpenAiPermissionMissing",
        _ => "OpenAiDisconnected"
    };
}

/// <summary>Contains the exact model identifier and provider-supplied label.</summary>
public sealed record OpenAiAccountModel(string Slug, string DisplayName);

/// <summary>Represents an account validation failure using a TextAid resource key.</summary>
public sealed class OpenAiAccountException(string resourceKey) : Exception(resourceKey);
