namespace TextAid.Core;

/// <summary>Renders the deliberately small TextAid prompt-template language.</summary>
public static class TemplateRenderer
{
    /// <summary>Validates that a template contains only the supported text and answer placeholders.</summary>
    public static void ValidateTemplate(string template)
    {
        ArgumentNullException.ThrowIfNull(template);
        int position = 0;
        while (position < template.Length)
        {
            int opening = template.IndexOf("{{", position, StringComparison.Ordinal);
            int unexpectedClosing = template.IndexOf("}}", position, StringComparison.Ordinal);
            if (unexpectedClosing >= 0 && (opening < 0 || unexpectedClosing < opening))
                throw new InvalidOperationException("A prompt template contains an unexpected closing placeholder.");
            if (opening < 0) break;

            int close = template.IndexOf("}}", opening + 2, StringComparison.Ordinal);
            if (close < 0) throw new InvalidOperationException("A prompt template contains an unclosed placeholder.");
            string placeholder = template[(opening + 2)..close].Trim();
            if (!placeholder.Equals("text", StringComparison.Ordinal) && !placeholder.Equals("answer", StringComparison.Ordinal))
                throw new InvalidOperationException($"Unsupported prompt placeholder '{{{{{placeholder}}}}}'.");
            position = close + 2;
        }
    }

    /// <summary>Renders text and an optional user answer without interpreting braces inside supplied values.</summary>
    public static string Render(string template, string text, string? answer = null)
    {
        ValidateTemplate(template);
        ArgumentNullException.ThrowIfNull(text);
        answer ??= string.Empty;
        var rendered = new System.Text.StringBuilder(template.Length + text.Length + answer.Length);
        int position = 0;
        while (position < template.Length)
        {
            int opening = template.IndexOf("{{", position, StringComparison.Ordinal);
            if (opening < 0)
            {
                rendered.Append(template, position, template.Length - position);
                break;
            }

            rendered.Append(template, position, opening - position);
            int close = template.IndexOf("}}", opening + 2, StringComparison.Ordinal);
            string placeholder = template[(opening + 2)..close].Trim();
            rendered.Append(placeholder.Equals("text", StringComparison.Ordinal) ? text : answer);
            position = close + 2;
        }

        return rendered.ToString();
    }

    /// <summary>Builds the provider request while keeping the captured text and action template intact.</summary>
    public static TextTransformationRequest RenderRequest(ActionDefinition action, InvocationSession session, string inputText,
        string? supplementaryInstructions, TextTransformationSettings settings)
    {
        string instruction = session.IsFreeMode
            ? "Respond directly to the user message."
            : Render(action.PromptTemplate, inputText, supplementaryInstructions);

        if (!session.IsFreeMode && action.IsReserved && session.ManualInputLanguage is { } source)
        {
            LanguageOption target = LanguageCatalog.Get(session.OutputLanguage);
            instruction = $"You are a professional {source.EnglishName} to {target.EnglishName} translator. Your input is always in {source.EnglishName}.\n\n{instruction}"
                + $"\n\nSOURCE LANGUAGE = {source.EnglishName} ({source.Code}). GENERATION LANGUAGE = {target.EnglishName} ({target.Code})."
                + $" Translate the {source.EnglishName} meaning, even for words spelled identically in {target.EnglishName}.";
            inputText = $"Translate the {source.EnglishName} text \"{inputText}\" into {target.EnglishName}.";
        }
        else
        {
            instruction = ApplyOutputLanguage(instruction, session);
        }

        instruction += session.MarkdownOutputEnabled
            ? "\n\nFormat the entire result as GitHub-flavored Markdown. Use Markdown only; do not wrap it in a fenced code block unless the requested content itself is code."
            : "\n\nReturn plain text only. Do not use Markdown syntax, including headings, emphasis markers, lists, tables, links, block quotes, or fenced code blocks.";
        instruction += "\n\nEMOJI POLICY: Preserve every emoji from the input exactly as it appears. Do not introduce emojis, icons, or decorative symbols unless the user explicitly requests them in this invocation. Do not remove or alter input emojis unless the user explicitly asks you to do so.";
        if (!session.IsFreeMode && !string.IsNullOrWhiteSpace(supplementaryInstructions) && !ContainsAnswerPlaceholder(action.PromptTemplate))
            instruction += $"\n\nAdditional user instructions for this invocation:\n{supplementaryInstructions}";
        return new TextTransformationRequest(inputText, instruction, settings);
    }

    private static string ApplyOutputLanguage(string instruction, InvocationSession session)
    {
        if (session.ManualInputLanguage is { } source)
            instruction += $"\n\nSOURCE LANGUAGE = {source.EnglishName} ({source.Code}). Interpret the input in this language.";

        if (!session.OutputLanguage.Equals("Unchanged", StringComparison.OrdinalIgnoreCase))
        {
            LanguageOption output = LanguageCatalog.Get(session.OutputLanguage);
            return $"{instruction}\n\nGENERATION LANGUAGE = {output.EnglishName} ({output.Code}). Write the entire result in this language. Do not return the result in the source language unless it is {output.EnglishName}.";
        }

        string? inputLanguage = session.ManualInputLanguage?.Code ?? session.DetectedInputLanguage;
        string origin = session.ManualInputLanguage is null ? "detected" : "selected";
        return inputLanguage is null
            ? $"{instruction}\n\nWrite the result in the same language or languages as the input. Do not translate it."
            : $"{instruction}\n\nGENERATION LANGUAGE = {inputLanguage}. This is the {origin} language tag of the input. Write the entire result in this language; do not translate it into another language.";
    }

    /// <summary>Determines whether the template explicitly places the user answer.</summary>
    public static bool ContainsAnswerPlaceholder(string template)
    {
        ValidateTemplate(template);
        int position = 0;
        while (position < template.Length)
        {
            int opening = template.IndexOf("{{", position, StringComparison.Ordinal);
            if (opening < 0) return false;
            int close = template.IndexOf("}}", opening + 2, StringComparison.Ordinal);
            if (template[(opening + 2)..close].Trim().Equals("answer", StringComparison.Ordinal)) return true;
            position = close + 2;
        }

        return false;
    }
}
