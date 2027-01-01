namespace TextAid.Core;

/// <summary>Chooses the translation destination for the immediate invocation route.</summary>
public static class QuickTranslationRouting
{
    /// <summary>Returns the appropriate destination for a detected source language.</summary>
    public static string SelectDestination(string? detectedLanguage, string userLanguage, string preferredTranslationLanguage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(detectedLanguage);
        ArgumentException.ThrowIfNullOrWhiteSpace(userLanguage);
        ArgumentException.ThrowIfNullOrWhiteSpace(preferredTranslationLanguage);
        if (Matches(detectedLanguage, userLanguage)) return preferredTranslationLanguage;
        if (Matches(detectedLanguage, preferredTranslationLanguage)) return userLanguage;
        return userLanguage;
    }

    /// <summary>Compares languages by base code so regional variants use the same translation direction.</summary>
    public static bool Matches(string? first, string second) =>
        !string.IsNullOrWhiteSpace(first) &&
        first.Split('-')[0].Equals(second.Split('-')[0], StringComparison.OrdinalIgnoreCase);
}
