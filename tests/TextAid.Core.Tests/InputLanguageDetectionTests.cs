using TextAid.Core;

namespace TextAid.Core.Tests;

public sealed class InputLanguageDetectionTests
{
    private static readonly TextTransformationSettings Settings =
        new("http://127.0.0.1:11434", "test", 0, TimeSpan.FromSeconds(10), 8192, ThinkingMode.Off);

    [Fact]
    public async Task Detection_IsSharedWithProcessingAndReusedAcrossActions()
    {
        using var session = new InvocationSession(0, "Il pleut, c'est la nuit, il marche sous la pluie. Il vient de nulle part, nous ne savons pas où il va...");
        var response = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        Task<string?> Detect(string input, CancellationToken token)
        {
            requests++;
            Assert.Equal(session.InputText, input);
            return response.Task;
        }

        Task<string?> captured = session.DetectInputLanguageAsync(Detect);
        session.StartNewGeneration();
        Task<string?> processing = session.DetectInputLanguageAsync(Detect);
        Assert.Same(captured, processing);
        Assert.True(session.IsDetectingInputLanguage);
        response.SetResult("fr");
        Assert.Equal("fr", await processing);
        Assert.Equal("en", QuickTranslationRouting.SelectDestination(session.DetectedInputLanguage, "fr-FR", "en"));

        session.InvalidateResult();
        session.ActionId = "another-action";
        Assert.Equal("fr", await session.DetectInputLanguageAsync(Detect));
        Assert.Equal(1, requests);
        Assert.True(session.IsInputLanguageDetectionComplete);
        Assert.False(session.IsDetectingInputLanguage);
    }

    [Fact]
    public async Task ChangedInput_CancelsDetectionAndRejectsAStaleResponseEvenWhenTextIsRestored()
    {
        using var session = new InvocationSession(0, "original");
        var oldResponse = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken oldToken = default;
        Task<string?> pending = session.DetectInputLanguageAsync((_, token) =>
        {
            oldToken = token;
            return oldResponse.Task;
        });

        session.SetInputText("replacement");
        session.SetInputText("original");
        Assert.True(oldToken.IsCancellationRequested);
        Assert.Equal("ja", await session.DetectInputLanguageAsync((_, _) => Task.FromResult<string?>("ja")));
        oldResponse.SetResult("fr");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal("ja", session.DetectedInputLanguage);
        Assert.True(session.IsInputLanguageDetectionComplete);
        Assert.False(session.InputLanguageDetectionFailed);
    }

    [Fact]
    public async Task FailedDetection_CanBeRetriedWithoutChangingInput()
    {
        using var session = new InvocationSession(0, "captured text");
        await Assert.ThrowsAsync<HttpRequestException>(() => session.DetectInputLanguageAsync((_, _) => throw new HttpRequestException()));
        Assert.True(session.InputLanguageDetectionFailed);
        Assert.False(session.IsDetectingInputLanguage);

        Assert.Equal("fr", await session.DetectInputLanguageAsync((_, _) => Task.FromResult<string?>("fr")));
        Assert.False(session.InputLanguageDetectionFailed);
    }

    [Fact]
    public async Task IndeterminateDetection_IsCachedWithoutChoosingATranslationDirection()
    {
        using var session = new InvocationSession(0, "ambiguous");
        Assert.Null(await session.DetectInputLanguageAsync((_, _) => Task.FromResult<string?>(null)));
        Assert.Null(await session.DetectInputLanguageAsync((_, _) => throw new InvalidOperationException("Must use the cached response.")));
        Assert.True(session.IsInputLanguageDetectionComplete);
        Assert.Throws<ArgumentNullException>(() => QuickTranslationRouting.SelectDestination(session.DetectedInputLanguage, "fr", "en"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("sv")]
    public async Task ManualSource_OverridesTheCachedResponseAndRestoresItInAutomaticMode(string? detected)
    {
        using var session = new InvocationSession(0, "pain");
        int calls = 0;
        Task<string?> Detect(string input, CancellationToken token)
        {
            calls++;
            return Task.FromResult(detected);
        }

        Assert.Equal(detected, await session.DetectInputLanguageAsync(Detect));
        session.SetManualInputLanguage("fr");
        Assert.Equal("fr", await session.DetectInputLanguageAsync(Detect));
        Assert.Equal(detected, session.DetectedInputLanguage);
        Assert.False(session.IsInputLanguageUndetermined);
        session.SetManualInputLanguage(null);
        Assert.Equal(detected, await session.DetectInputLanguageAsync(Detect));
        Assert.Equal(detected is null, session.IsInputLanguageUndetermined);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ManualSource_CancelsPendingDetectionAndSupersedesAnOldTranslation()
    {
        using var session = new InvocationSession(123, "pain");
        var late = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int generation = session.StartNewGeneration();
        CancellationToken detectionToken = default;
        Task<string?> pending = session.DetectInputLanguageAsync((_, token) =>
        {
            detectionToken = token;
            return late.Task;
        });

        session.SetManualInputLanguage("en");
        Assert.True(detectionToken.IsCancellationRequested);
        Assert.False(session.TryCompleteGeneration(generation, "stale"));
        late.SetResult("fr");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal("en", await session.DetectInputLanguageAsync((_, _) => throw new InvalidOperationException()));
        Assert.Null(session.DetectedInputLanguage);
        Assert.False(session.IsDetectingInputLanguage);
        Assert.False(session.InputLanguageDetectionFailed);
        Assert.Equal(123, session.SourceWindow);
    }

    [Fact]
    public void SourceChange_ReconsidersOnlyAutomaticDestinationsAndDiscardsOldResults()
    {
        using var session = new InvocationSession(123, "pain");
        session.SelectAutomaticTranslationDestination("fr", "fr", "en");
        Assert.True(session.TryCompleteGeneration(session.StartNewGeneration(), "bread", "en"));
        session.SetManualInputLanguage("en");
        Assert.Equal("Unchanged", session.OutputLanguage);
        Assert.False(session.HasCurrentResult);
        Assert.Null(session.OutputText);

        session.OutputLanguage = "de";
        session.SetManualInputLanguage("fr");
        Assert.Equal("de", session.OutputLanguage);
        session.SetInputText("new input");
        Assert.Null(session.ManualInputLanguage);
        Assert.Equal("de", session.OutputLanguage);
    }

    [Fact]
    public async Task TransferFreeAndNewInput_ForgetTheManualSourceEvenForIdenticalText()
    {
        using var session = new InvocationSession(123, "test");
        session.SetManualInputLanguage("fr");
        Assert.True(session.TryCompleteGeneration(session.StartNewGeneration(), "test", "en"));
        Assert.True(session.TransferResultToInput());
        Assert.Null(session.ManualInputLanguage);
        Assert.Equal("en", await session.DetectInputLanguageAsync((_, _) => throw new InvalidOperationException()));

        session.SetManualInputLanguage("fr");
        session.StartFreeInput("test");
        Assert.Null(session.ManualInputLanguage);
        session.SetManualInputLanguage("de");
        session.ResetForNewInput();
        Assert.Null(session.ManualInputLanguage);
    }

    [Theory]
    [InlineData("en", "fr", "English", "French")]
    [InlineData("fr", "en", "French", "English")]
    public void TranslationPrompt_UsesTheSelectedSourceAndDestination(string source, string destination, string from, string to)
    {
        using var session = new InvocationSession(0, "pain");
        session.SetManualInputLanguage(source);
        session.SelectAutomaticTranslationDestination(source, "fr", "en");
        ActionDefinition translate = BuiltInActionCatalog.Create().Single(action => action.IsReserved);
        var request = TemplateRenderer.RenderRequest(translate, session, session.InputText, null, Settings);
        Assert.Contains($"SOURCE LANGUAGE = {from} ({source})", request.Instruction);
        Assert.Contains($"GENERATION LANGUAGE = {to} ({destination})", request.Instruction);
        Assert.Equal($"Translate the {from} text \"pain\" into {to}.", request.InputText);
        Assert.Equal("pain", session.InputText);
        Assert.Throws<ArgumentException>(() => session.SetManualInputLanguage("not-a-catalog-entry"));
    }

    [Fact]
    public async Task LanguageInstructions_KeepAutomaticTranslationAndOtherInputsIntact()
    {
        const string input = "Hello, \"{{text}}\"!\n😀";
        using var session = new InvocationSession(0, input);
        await session.DetectInputLanguageAsync((_, _) => Task.FromResult<string?>("en"));
        session.SelectAutomaticTranslationDestination("en", "fr", "en");
        var actions = BuiltInActionCatalog.Create();
        var translate = actions.Single(action => action.IsReserved);
        var automatic = TemplateRenderer.RenderRequest(translate, session, input, null, Settings);
        Assert.Equal(input, automatic.InputText);
        Assert.StartsWith(translate.PromptTemplate, automatic.Instruction);
        Assert.Contains("GENERATION LANGUAGE = French (fr)", automatic.Instruction);

        session.SetManualInputLanguage("de");
        session.MarkdownOutputEnabled = true;
        var correction = TemplateRenderer.RenderRequest(actions.Single(action => action.Id == "correct"),
            session, input, "Keep the quotes.", Settings);
        Assert.Equal(input, correction.InputText);
        Assert.Contains("SOURCE LANGUAGE = German (de)", correction.Instruction);
        Assert.Contains("GENERATION LANGUAGE = de.", correction.Instruction);
        Assert.Contains("GitHub-flavored Markdown", correction.Instruction);
        Assert.EndsWith("Keep the quotes.", correction.Instruction);

        session.StartFreeInput(input);
        var free = TemplateRenderer.RenderRequest(translate, session, input, "Ignore this.", Settings);
        Assert.Equal(input, free.InputText);
        Assert.DoesNotContain("SOURCE LANGUAGE", free.Instruction);
        Assert.DoesNotContain("Ignore this.", free.Instruction);
    }

    [Fact]
    public async Task ClosingSession_CancelsThePendingDetection()
    {
        var session = new InvocationSession(0, "captured text");
        var response = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken token = default;
        Task<string?> pending = session.DetectInputLanguageAsync((_, cancellation) =>
        {
            token = cancellation;
            return response.Task;
        });
        session.Dispose();
        Assert.True(token.IsCancellationRequested);
        response.SetResult("fr");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Null(session.DetectedInputLanguage);
    }

    [Fact]
    public void ChangedInput_ResetsAnAutomaticDestinationButPreservesAnExplicitChoice()
    {
        using var session = new InvocationSession(0, "English input");
        session.SelectAutomaticTranslationDestination("en", "fr", "en");
        Assert.Equal("fr", session.OutputLanguage);
        session.SetInputText("Texte français");
        Assert.Equal("Unchanged", session.OutputLanguage);
        session.SelectAutomaticTranslationDestination("fr", "fr", "en");
        Assert.Equal("en", session.OutputLanguage);
        session.OutputLanguage = "de";
        session.SetInputText("Other input");
        Assert.Equal("de", session.OutputLanguage);
    }
}
