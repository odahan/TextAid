using System.Text.Json;
using OD.AI;
using TextAid.Core;

namespace TextAid.AI;

/// <summary>Reuses TextAid's existing DPAPI registration and provides an exclusive lease per protected record.</summary>
public sealed class TextAidAccountVault(ISecretVault secrets, string lockDirectory) : IChatGptAccountVault
{
    private const string HostReference = "openai-account-host";

    /// <summary>Uses the stored TextAid records and per-user lease directory.</summary>
    public TextAidAccountVault() : this(new DpapiSecretVault(),
        Path.Combine(UserConfiguration.GetUserDataDirectory(), "secrets", "locks")) { }

    /// <inheritdoc />
    public async ValueTask<IAsyncDisposable> AcquireLeaseAsync(string applicationName, string? reference,
        CancellationToken cancellationToken)
    {
        string key = RecordKey(applicationName, reference);
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(lockDirectory);
        string path = Path.Combine(lockDirectory, key + ".lock");
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
            {
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public string? Read(string applicationName, string? reference)
    {
        string key = RecordKey(applicationName, reference);
        if (secrets.TryGetSecret(key, out string value)) return value;
        if (reference is not null || !secrets.TryGetSecret(OpenAiAccountSession.Reference, out string legacy)) return null;

        using var document = JsonDocument.Parse(legacy);
        if (!document.RootElement.TryGetProperty("host_id", out JsonElement host) ||
            host.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(host.GetString()))
            return null;

        string identity = JsonSerializer.Serialize(new { host_id = host.GetString() });
        secrets.SetSecret(key, identity);
        return identity;
    }

    /// <inheritdoc />
    public void Write(string applicationName, string? reference, string value) =>
        secrets.SetSecret(RecordKey(applicationName, reference), value);

    /// <inheritdoc />
    public void Remove(string applicationName, string? reference) =>
        secrets.RemoveSecret(RecordKey(applicationName, reference));

    private static string RecordKey(string applicationName, string? reference)
    {
        if (applicationName != "TextAid" || reference is not (null or OpenAiAccountSession.Reference))
            throw new ArgumentException("Unknown TextAid account registration.");
        return reference ?? HostReference;
    }
}
