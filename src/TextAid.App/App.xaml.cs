using System.IO;
using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using TextAid.Core;
using OD.AI;
using TextAid.AI;
using TextAid.Platform.Windows;
using TextAid.App.Views;
using TextAid.App.Localization;
using TextAid.App.ViewModels;

namespace TextAid.App;

/// <summary>Owns the resident tray lifecycle and one active invocation session.</summary>
public partial class App : Application
{
    /// <summary>Gets the display version without the commit identifier added by the build.</summary>
    internal static string DisplayVersion { get; } =
        typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+', 2)[0]
        ?? typeof(App).Assembly.GetName().Version?.ToString(3)
        ?? string.Empty;

    private const int DefaultActionOutputTokenBudget = 16_384;
    private KeyboardHook? hook;
    private TrayIcon? tray;
    private MainWindow? sessionWindow;
    private SettingsWindow? settingsWindow;
    private StartupNoticeWindow? startupNoticeWindow;
    private AboutWindow? aboutWindow;
    private UpdateWindow? updateWindow;
    private ActionsWindow? actionsWindow;
    private TranslationReviewWindow? translationReviewWindow;
    private Mutex? instanceMutex;
    private ResultActions resultActions = null!;
    private readonly OllamaChatClientFactory ollamaChatClientFactory = new();
    private readonly AiClientFactory chatClientFactory = new();
    private readonly OpenAiAccountSession accountSession = new();
    private bool enabled = true;
    private string? actionsDirectory;
    private string? localeFallbackNotice;
    private bool isUiTranslationRequired;
    private CancellationTokenSource? startupWarmupCancellation;
    private DebugSessionLog debugLog = DebugSessionLog.Start(false, false, Path.GetTempPath());

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        instanceMutex = new Mutex(true, @"Local\TextAid.SingleInstance", out bool isFirstInstance);
        if (!isFirstInstance)
        {
            instanceMutex.Dispose();
            instanceMutex = null;
            Shutdown();
            return;
        }

        ConfigurationSnapshot configuration;
        try
        {
            UserConfiguration.EnsureCreated();
            configuration = UserConfiguration.LoadConfiguration();
            _ = UserConfiguration.LoadDebugMode();
            _ = UserConfiguration.LoadFullDebugMode();
            _ = UserConfiguration.LoadLocalizationPreferences();
            _ = UserConfiguration.LoadActionPresetIds();
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.Text.Json.JsonException or IOException or ArgumentException)
        {
            ShowConfigurationRecovery();
            Shutdown();
            return;
        }
        ConfigureDebugLog();
        resultActions = new ResultActions(new Win32ResultActions(diagnostic => debugLog.Write(diagnostic.Stage,
            ("targetWindow", (long)diagnostic.TargetWindow),
            ("foregroundWindow", (long)diagnostic.ForegroundWindow),
            ("focusedWindow", (long)diagnostic.FocusedWindow),
            ("focusWithinTarget", diagnostic.FocusWithinTarget),
            ("inputsSent", diagnostic.InputsSent),
            ("nativeError", diagnostic.NativeError))));
        actionsDirectory = UserConfiguration.EnsureActionsDirectory();
        ApplyCachedLocale(configuration.UserLanguage, UserConfiguration.LoadLocalizationPreferences().PreferEnglishUi);
        new ActionLoader(configuration.Profiles.Select(profile => profile.Id), actionsDirectory).Load();
        ConfigureKeyboardHook(configuration);
        using Stream icon = GetResourceStream(new Uri("pack://application:,,,/TextAid;component/Assets/TextAid.ico")).Stream;
        tray = new TrayIcon(icon);
        tray.Clicked += () => Dispatcher.BeginInvoke(ShowTrayMenu);
        if (localeFallbackNotice is not null) tray.ShowInfo(localeFallbackNotice);
        debugLog.Write("application-started");
        ScheduleStartupWarmup();
        Dispatcher.BeginInvoke(new Action(() => _ = CheckInitialProviderAsync()));
    }

    /// <summary>Offers the configuration file for manual repair when startup cannot load it.</summary>
    private static void ShowConfigurationRecovery()
    {
        string path = Path.Combine(UserConfiguration.GetUserDataDirectory(), "config.json");
        MessageBoxResult choice = MessageBox.Show(
            $"TextAid cannot load its configuration.\n\n{path}\n\nOpen it in Notepad for repair?",
            "TextAid configuration error",
            MessageBoxButton.YesNo,
            MessageBoxImage.Error);
        if (choice != MessageBoxResult.Yes) return;
        try
        {
            var startInfo = new ProcessStartInfo("notepad.exe") { UseShellExecute = true };
            startInfo.ArgumentList.Add(path);
            Process.Start(startInfo);
        }
        catch (Exception) { }
    }

    private Task CheckInitialProviderAsync()
    {
        try
        {
            ConfigurationSnapshot configuration = UserConfiguration.LoadConfiguration();
            if (!configuration.HasEnabledConfiguredProvider()) ShowStartupNotice();
        }
        catch
        {
            debugLog.Write("startup-provider-check-failed");
            ShowStartupNotice();
        }

        return Task.CompletedTask;
    }

    /// <summary>Restarts delayed preload for the enabled local profile after startup or a settings change.</summary>
    private void ScheduleStartupWarmup()
    {
        startupWarmupCancellation?.Cancel();
        startupWarmupCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        CancellationToken token = cancellation.Token;
        startupWarmupCancellation = cancellation;
        _ = Task.Run(async () =>
        {
            try
            {
                var preload = new StartupModelWarmup(
                    GetStartupWarmupSettings,
                    (settings, token) => ollamaChatClientFactory.TestConnectionAsync(settings.Endpoint, ConnectionCategory.ThisDeviceOnly, token),
                    async (settings, token) =>
                    {
                        OllamaModelState? state = await ollamaChatClientFactory.GetModelStateAsync(settings, token);
                        if (state is null && !await ollamaChatClientFactory.WarmupAsync(settings, token))
                            debugLog.Write("startup-local-model-warmup-unconfirmed");
                        if (debugLog.Path is not null) await LogModelStateAsync(settings, token);
                    },
                    eventName => debugLog.Write(eventName));
                await preload.RunAsync(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception exception) { debugLog.WriteException("startup-model-warmup", exception); }
        });
    }

    /// <summary>Returns only an explicitly enabled local Ollama profile with a selected model.</summary>
    private static TextTransformationSettings? GetStartupWarmupSettings()
    {
        ConfigurationSnapshot configuration = UserConfiguration.LoadConfiguration();
        ConnectionDefinition? connection = configuration.Connections.FirstOrDefault(candidate =>
            candidate.Category == ConnectionCategory.ThisDeviceOnly && candidate.IsEnabled
            && candidate.Provider.Equals("ollama", StringComparison.OrdinalIgnoreCase));
        ModelProfile? profile = configuration.Profiles.FirstOrDefault(candidate =>
            candidate.ConnectionId.Equals(connection?.Id, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(candidate.Model));
        return connection is not null && profile is not null ? CreateTransformationSettings(profile, connection) : null;
    }

    /// <summary>Logs optional server state without making diagnostic failures interrupt inference.</summary>
    private async Task<OllamaModelState?> LogModelStateAsync(TextTransformationSettings settings, CancellationToken token)
    {
        try
        {
            OllamaModelState? state = await ollamaChatClientFactory.GetModelStateAsync(settings with { Timeout = TimeSpan.FromSeconds(3) }, token);
            debugLog.Write("local-model-state", ("loaded", state is not null), ("requestedContext", settings.ContextSize),
                ("loadedContext", state?.ContextSize), ("sizeBytes", state?.SizeBytes), ("vramBytes", state?.VramBytes),
                ("gpuMemoryPercent", state?.GpuMemoryPercent), ("expiresAtUnixSeconds", state?.ExpiresAt?.ToUnixTimeSeconds()));
            return state;
        }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            debugLog.WriteException("local-model-state", exception);
            return null;
        }
    }

    private void ShowStartupNotice()
    {
        if (startupNoticeWindow is { IsVisible: true }) return;
        if (settingsWindow is not null || aboutWindow is not null || updateWindow is not null) return;
        startupNoticeWindow = new StartupNoticeWindow();
        startupNoticeWindow.SettingsRequested += (_, _) => ShowSettings();
        startupNoticeWindow.Closed += (_, _) => startupNoticeWindow = null;
        startupNoticeWindow.ShowDialog();
    }

    private async Task CaptureWithFeedbackAsync(nint source, uint? clipboardSequence = null, InvocationShortcut shortcut = InvocationShortcut.Choose)
    {
        try
        {
            await CaptureAsync(source, clipboardSequence, shortcut);
        }
        catch (Exception exception)
        {
            debugLog.WriteException("capture", exception);
            tray?.ShowError((string)FindResource("SessionError"));
        }
    }

    /// <summary>Shows the session before applying its clipboard and configuration data.</summary>
    private async Task CaptureAsync(nint source, uint? clipboardSequence, InvocationShortcut shortcut)
    {
        if (!enabled || sessionWindow is not null || updateWindow is not null) return;
        long started = Stopwatch.GetTimestamp();
        var session = new InvocationSession(source, string.Empty);
        var window = new MainWindow(session, ShowTrayMenu, ReplaceOutput, CopyResult,
            (owner, invocation) => StartTransformation(owner, invocation), EditInstructions, ResetSession,
            StartFreeTransformation, isUiTranslationRequired);
        sessionWindow = window;
        window.Closed += (_, _) => sessionWindow = null;
        window.ContentRendered += (_, _) => debugLog.Write("session-first-render",
            ("elapsedMs", Stopwatch.GetElapsedTime(started).TotalMilliseconds));

        CancellationToken token = session.Cancellation.Token;
        Task<(string Text, bool Failed)> capture = ReadCapturedTextAsync(clipboardSequence, token);
        window.Show();

        try
        {
            var preparation = Task.Run(() =>
            {
                ConfigurationSnapshot configuration = UserConfiguration.LoadConfiguration();
                IReadOnlyList<ActionDefinition> actions = new ActionLoader(configuration.Profiles.Select(profile => profile.Id), actionsDirectory).Load();
                IReadOnlyList<ModelProfile> profiles = new ProfileResolver(configuration, new DpapiSecretVault()).GetSelectableProfiles();
                return (Configuration: configuration, Actions: actions, Profiles: profiles,
                    PresetIds: UserConfiguration.LoadActionPresetIds(),
                    IsFullLogActive: UserConfiguration.LoadDebugMode() && UserConfiguration.LoadFullDebugMode());
            }, token);
            await Task.WhenAll(capture, preparation);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background, token);

            var (input, failed) = await capture;
            var prepared = await preparation;
            bool hasInput = !string.IsNullOrWhiteSpace(input);
            bool translate = shortcut == InvocationShortcut.Translate;
            string status = (string)FindResource(failed ? "ClipboardError"
                : !hasInput ? "EnterTextMessage"
                : translate ? "TranslatingCapturedTextMessage"
                : "ReadyToProcessMessage");
            window.SetFullLogActive(prepared.IsFullLogActive);
            window.RefreshModelChoices(prepared.Configuration, prepared.Profiles);
            window.CompleteCapture(input, prepared.Actions, prepared.PresetIds, translate ? "translate" : null, status, failed);
            debugLog.Write("session-prepared", ("elapsedMs", Stopwatch.GetElapsedTime(started).TotalMilliseconds));

            if (failed || !hasInput) return;
            ActionDefinition translation = prepared.Actions.Single(action => action.Id.Equals("translate", StringComparison.OrdinalIgnoreCase));
            if (translate) StartTransformation(window, session, preparedAction: translation);
            else _ = DetectCapturedLanguageAsync(session, window, translation);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            debugLog.WriteException("session-preparation", exception);
            if (token.IsCancellationRequested) return;
            window.CompleteCapture(string.Empty, [], [], null, (string)FindResource("SessionError"), failed: true);
        }
    }

    /// <summary>Captures the verified clipboard contents and records opt-in diagnostics off the UI thread.</summary>
    private async Task<(string Text, bool Failed)> ReadCapturedTextAsync(uint? clipboardSequence, CancellationToken token)
    {
        if (clipboardSequence is not uint sequence) return (string.Empty, false);

        try
        {
            string text = await ClipboardReader.ReadUnicodeTextAsync(sequence, token).ConfigureAwait(false) ?? string.Empty;
            token.ThrowIfCancellationRequested();
            debugLog.Write("capture-completed", ("hasCopiedText", true), ("inputLength", text.Length));
            debugLog.WriteFullText("clipboard-input", text);
            return (text, false);
        }
        catch (InvalidOperationException exception)
        {
            debugLog.WriteException("clipboard-read", exception);
            return (string.Empty, true);
        }
    }

    /// <summary>Starts shared language detection using the captured action snapshot without reloading action files.</summary>
    private async Task DetectCapturedLanguageAsync(InvocationSession session, MainWindow window, ActionDefinition translation)
    {
        try
        {
            await session.DetectInputLanguageAsync(async (input, token) =>
            {
                ProfileResolution resolution = await Task.Run(() =>
                {
                    ConfigurationSnapshot configuration = UserConfiguration.LoadConfiguration();
                    return new ProfileResolver(configuration, new DpapiSecretVault()).Resolve(translation.ProfileId);
                }, token);
                token.ThrowIfCancellationRequested();
                if (resolution.Kind == ProfileResolutionKind.UserConfirmationRequired && !ConfirmDowngrade(window, resolution.Status))
                {
                    throw new InvalidOperationException("The language detection configuration downgrade was cancelled.");
                }
                if (resolution.Connection is not null && session.State != InvocationState.Transforming)
                {
                    window.SetActiveConnection(resolution.Connection, resolution.Profile!);
                }
                return await DetectLanguageWithResolutionAsync(input, resolution, translation, token);
            });
        }
        catch (OperationCanceledException)
        {
            debugLog.Write("language-detection-cancelled");
        }
        catch (Exception exception)
        {
            debugLog.WriteException("language-detection", exception);
        }
    }

    /// <summary>Runs provider setup, inference, and response parsing entirely off the UI thread.</summary>
    private async Task<string?> DetectLanguageWithResolutionAsync(string input, ProfileResolution resolution, ActionDefinition action, CancellationToken token)
    {
        debugLog.Write("language-detection-started", ("inputLength", input.Length));
        string? language = await Task.Run(async () =>
        {
            if (resolution.Kind == ProfileResolutionKind.Failed || resolution.Connection is null || resolution.Profile is null)
            {
                throw new InvalidOperationException(resolution.Status);
            }
            var transformation = new MafTextTransformationService(
                (_, token) => chatClientFactory.CreateAsync(resolution.Connection, resolution.Profile, token),
                resolution.Connection.Provider.Equals("ollama", StringComparison.OrdinalIgnoreCase),
                maxOutputTokens: resolution.Connection.Provider == "openai-account" ? null : 128,
                reportDiagnostics: diagnostics => LogInferenceDiagnostics("language-detection-timing", diagnostics),
                honorConfiguredTimeout: resolution.Connection.Provider == "openai-account");
            var detection = new AiLanguageDetectionService(transformation);
            return await detection.DetectAsync(input, action.ApplyInferenceSettings(CreateTransformationSettings(resolution.Profile, resolution.Connection)), token);
        }, token);
        token.ThrowIfCancellationRequested();
        debugLog.Write("language-detection-completed", ("identified", language is not null));
        return language;
    }

    private async Task TransformAsync(InvocationSession session, MainWindow window, string inputText, ActionDefinition action, string? supplementaryInstructions, int generation)
    {
        CancellationToken token = session.Cancellation.Token;
        string? pinnedProfileId = session.RunningProfileId;
        try
        {
            var (resolver, resolution) = await Task.Run(() =>
            {
                ConfigurationSnapshot configuration = UserConfiguration.LoadConfiguration();
                var profileResolver = new ProfileResolver(configuration, new DpapiSecretVault());
                return (profileResolver, profileResolver.Resolve(pinnedProfileId ?? action.ProfileId, exact: pinnedProfileId is not null));
            }, token);
            if (token.IsCancellationRequested || !window.IsLoaded || generation != session.Generation) return;
            resolution = resolution with { Status = LocalizeResolutionStatus(resolution.Status) };
            await TransformWithResolutionAsync(session, window, inputText, action, supplementaryInstructions, resolver, resolution, generation);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            debugLog.WriteException("configuration", exception);
            if (window.IsLoaded && generation == session.Generation)
                window.ShowFailure(session.RunningProfileId is null ? await GetRecoveryMessageAsync(UserFacingFailure.Configuration) : UserFacingErrorMapper.GetMessage(UserFacingFailure.Configuration));
        }
        finally
        {
            if (window.IsLoaded && generation == session.Generation) window.ResetModelChoice();
        }
    }

    private async Task TransformWithResolutionAsync(InvocationSession session, MainWindow window, string inputText, ActionDefinition action, string? supplementaryInstructions, ProfileResolver resolver, ProfileResolution resolution, int generation)
    {
        CancellationToken token = session.Cancellation.Token;
        try
        {
            if (resolution.Kind == ProfileResolutionKind.Failed || resolution.Profile is null || resolution.Connection is null)
            {
                debugLog.Write("configuration-rejected", ("requestedCategory", resolution.RequestedCategory));
                window.ShowFailure(session.RunningProfileId is null
                    ? await GetRecoveryMessageAsync(UserFacingFailure.Configuration, resolution.Status)
                    : resolution.Status);
                return;
            }

            if (resolution.Kind == ProfileResolutionKind.UserConfirmationRequired && !ConfirmDowngrade(window, resolution.Status))
            {
                window.ShowFailure((string)FindResource("ConfigurationDowngradeCancelledMessage"));
                return;
            }

            window.SetActiveConnection(resolution.Connection, resolution.Profile);
            if (resolution.Connection.Provider == "openai-account" && (action.ContextSizeOverride is not null || action.Thinking != ThinkingMode.Off))
                throw new OpenAiAccountException("OpenAiUnsupportedOptions");
            TextTransformationSettings settings = action.ApplyInferenceSettings(CreateTransformationSettings(resolution.Profile, resolution.Connection));

            window.ShowTransforming((string)FindResource("DetectingInputLanguageMessage"));
            string? detectedInputLanguage = await session.DetectInputLanguageAsync(
                (input, detectionToken) => DetectLanguageWithResolutionAsync(input, resolution, action, detectionToken)).WaitAsync(token);
            if (!window.IsLoaded || generation != session.Generation) return;
            if (!session.IsFreeMode && action.IsReserved && session.OutputLanguage.Equals("Unchanged", StringComparison.OrdinalIgnoreCase))
            {
                if (detectedInputLanguage is null)
                {
                    window.ShowFailure((string)FindResource("InputLanguageUndeterminedMessage"));
                    return;
                }
                ConfigurationSnapshot routingConfiguration = await Task.Run(UserConfiguration.LoadConfiguration, token);
                if (token.IsCancellationRequested || !window.IsLoaded || generation != session.Generation) return;
                session.SelectAutomaticTranslationDestination(
                    detectedInputLanguage, routingConfiguration.UserLanguage, routingConfiguration.PreferredTranslationLanguage);
                window.RefreshOutputLanguage();
            }

            if (resolution.Connection.Category == ConnectionCategory.ThisDeviceOnly
                && resolution.Connection.Provider.Equals("ollama", StringComparison.OrdinalIgnoreCase)
                && await LogModelStateAsync(settings, token) is null)
            {
                token.ThrowIfCancellationRequested();
                window.ShowTransforming((string)FindResource("WarmingUpLocalModelMessage"));
                debugLog.Write("local-model-warmup-started", ("model", settings.Model));
                await ollamaChatClientFactory.WarmupAsync(settings, token);
                debugLog.Write("local-model-warmup-completed", ("model", settings.Model));
                if (debugLog.Path is not null) await LogModelStateAsync(settings, token);
            }

            token.ThrowIfCancellationRequested();
            window.ShowTransforming(resolution.Status);
            debugLog.Write("transformation-started", ("category", resolution.Connection.Category), ("inputLength", inputText.Length));

            debugLog.Write("action-inference-settings", ("contextSize", settings.ContextSize), ("thinkingLevel", (int)settings.Thinking));
            string instruction = session.IsFreeMode
                ? "Respond directly to the user message."
                : TemplateRenderer.Render(action.PromptTemplate, inputText, supplementaryInstructions);
            string outputLanguageCode = string.IsNullOrWhiteSpace(session.OutputLanguage) ? "Unchanged" : session.OutputLanguage;
            if (!outputLanguageCode.Equals("Unchanged", StringComparison.OrdinalIgnoreCase))
            {
                LanguageOption outputLanguage = LanguageCatalog.Supported.Single(option => option.Code.Equals(outputLanguageCode, StringComparison.OrdinalIgnoreCase));
                instruction = $"{instruction}\n\nGENERATION LANGUAGE = {outputLanguage.EnglishName} ({outputLanguage.Code}). Write the entire result in this language. Do not return the result in the source language unless it is {outputLanguage.EnglishName}.";
            }
            else
            {
                instruction = detectedInputLanguage is null
                    ? $"{instruction}\n\nWrite the result in the same language or languages as the input. Do not translate it."
                    : $"{instruction}\n\nGENERATION LANGUAGE = {detectedInputLanguage}. This is the detected language tag of the input. Write the entire result in this language; do not translate it into another language.";
            }
            if (session.MarkdownOutputEnabled)
                instruction = $"{instruction}\n\nFormat the entire result as GitHub-flavored Markdown. Use Markdown only; do not wrap it in a fenced code block unless the requested content itself is code.";
            else
                instruction = $"{instruction}\n\nReturn plain text only. Do not use Markdown syntax, including headings, emphasis markers, lists, tables, links, block quotes, or fenced code blocks.";
            instruction = $"{instruction}\n\nEMOJI POLICY: Preserve every emoji from the input exactly as it appears. Do not introduce emojis, icons, or decorative symbols unless the user explicitly requests them in this invocation. Do not remove or alter input emojis unless the user explicitly asks you to do so.";
            if (!session.IsFreeMode && !string.IsNullOrWhiteSpace(supplementaryInstructions) && !TemplateRenderer.ContainsAnswerPlaceholder(action.PromptTemplate))
                instruction = $"{instruction}\n\nAdditional user instructions for this invocation:\n{supplementaryInstructions}";
            debugLog.WriteFullText("transformation-input", inputText);
            debugLog.WriteFullText("transformation-prompt", instruction);
            var resolvedTransformationService = new MafTextTransformationService(
                (_, token) => chatClientFactory.CreateAsync(resolution.Connection, resolution.Profile, token),
                resolution.Connection.Provider.Equals("ollama", StringComparison.OrdinalIgnoreCase),
                resolution.Connection.Provider == "openai-account" ? null : DefaultActionOutputTokenBudget,
                reportDiagnostics: diagnostics => LogInferenceDiagnostics("transformation-timing", diagnostics),
                reportPreview: preview => window.Dispatcher.BeginInvoke(() =>
                {
                    if (window.IsLoaded && generation == session.Generation && session.State == InvocationState.Transforming)
                        window.ShowPartialResult(preview);
                }), honorConfiguredTimeout: resolution.Connection.Provider == "openai-account");
            var request = new TextTransformationRequest(inputText, instruction, settings);
            string output = await Task.Run(() => resolvedTransformationService.TransformAsync(request, token), token);
            string? resultLanguage = outputLanguageCode.Equals("Unchanged", StringComparison.OrdinalIgnoreCase) ? detectedInputLanguage : outputLanguageCode;
            if (!window.IsLoaded || !session.TryCompleteGeneration(generation, output, resultLanguage)) return;
            session.SupplementaryInstructions = null;
            debugLog.Write("transformation-completed", ("outputLength", output.Length));
            debugLog.WriteFullText("transformation-output", output);
            window.ShowResult(output);
            if (debugLog.Path is not null && resolution.Connection.Category == ConnectionCategory.ThisDeviceOnly && resolution.Connection.Provider.Equals("ollama", StringComparison.OrdinalIgnoreCase))
                await LogModelStateAsync(settings, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Closing the session is a normal cancellation path.
            debugLog.Write("transformation-cancelled");
        }
        catch (OpenAiAccountException exception)
        {
            if (generation == session.Generation)
                await OfferProviderFailureDowngradeAsync(session, window, inputText, action, supplementaryInstructions, resolver, resolution,
                    UiStrings.TryGet(exception.Message) ?? UiStrings.Get("OpenAiRequestFailed"), generation);
        }
        catch (LanguageDetectionResponseException exception)
        {
            debugLog.WriteException("language-detection", exception);
            if (generation == session.Generation) window.ShowFailure((string)FindResource("InputLanguageInvalidResponseMessage"));
        }
        catch (Exception exception) when (exception is OperationCanceledException or OdAiException { Kind: OdAiErrorKind.Timeout })
        {
            debugLog.Write("transformation-timeout", ("timeoutSeconds", resolution.Profile?.Timeout.TotalSeconds));
            if (generation == session.Generation) await OfferProviderFailureDowngradeAsync(session, window, inputText, action, supplementaryInstructions, resolver, resolution, (string)FindResource("TransformationTimeoutError"), generation);
        }
        catch (Exception exception)
        {
            debugLog.WriteException("transformation", exception);
            OdAiException? providerError = GetProviderError(exception);
            if (providerError?.StatusCode is { } status) debugLog.Write("external-provider-response", ("httpStatus", (int)status));
            UserFacingFailure failureKind = providerError?.Kind == OdAiErrorKind.ModelNotFound ||
                exception is InvalidOperationException invalid && invalid.Message.Contains("model", StringComparison.OrdinalIgnoreCase)
                ? UserFacingFailure.Model
                : UserFacingFailure.Provider;
            string failure;
            if (resolution.Connection?.Provider == "openai-account" && providerError is not null)
            {
                try { failure = UiStrings.Get(await accountSession.GetFailureKeyAsync(providerError, "OpenAiRequestFailed", token)); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            }
            else
            {
                failure = resolution.Connection?.Category == ConnectionCategory.External && (providerError is not null || failureKind != UserFacingFailure.Model)
                    ? GetExternalProviderFailureMessage(exception)
                    : session.RunningProfileId is not null ? UserFacingErrorMapper.GetMessage(failureKind) : await GetRecoveryMessageAsync(failureKind);
            }
            if (generation == session.Generation) await OfferProviderFailureDowngradeAsync(session, window, inputText, action, supplementaryInstructions, resolver, resolution, failure, generation);
        }
    }

    /// <summary>Records numeric inference timings without user content or provider credentials.</summary>
    private void LogInferenceDiagnostics(string eventName, InferenceDiagnostics diagnostics) => debugLog.Write(eventName,
        ("elapsedMs", diagnostics.ElapsedMilliseconds), ("firstResponseMs", diagnostics.FirstResponseMilliseconds),
        ("serverTotalMs", diagnostics.TotalMilliseconds), ("loadMs", diagnostics.LoadMilliseconds),
        ("promptMs", diagnostics.PromptMilliseconds), ("generationMs", diagnostics.GenerationMilliseconds),
        ("inputTokens", diagnostics.InputTokens), ("outputTokens", diagnostics.OutputTokens),
        ("completed", diagnostics.Completed), ("cancelled", diagnostics.Cancelled));

    /// <summary>Maps safe OpenAI-compatible HTTP status categories without exposing response text or credentials.</summary>
    private string GetExternalProviderFailureMessage(Exception exception)
    {
        OdAiException? error = GetProviderError(exception);
        string key = (error?.Kind, (int?)error?.StatusCode) switch
        {
            (OdAiErrorKind.CredentialUnavailable or OdAiErrorKind.AccessDenied, _) or (_, 401 or 403) => "ExternalAuthenticationFailure",
            (OdAiErrorKind.ModelNotFound, _) or (_, 404) => "ExternalModelUnavailableFailure",
            (OdAiErrorKind.RateLimited or OdAiErrorKind.QuotaExceeded, _) or (_, 429) => "ExternalRateLimitFailure",
            (OdAiErrorKind.InvalidConfiguration, _) or (_, 400 or 422) => "ExternalRequestRejectedFailure",
            _ => "ExternalProviderRequestFailure"
        };
        return (string)FindResource(key);
    }

    /// <summary>Finds the safe classification if a layer wraps a provider error.</summary>
    private static OdAiException? GetProviderError(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is OdAiException error) return error;
        }
        return null;
    }

    /// <summary>Starts a user-requested transformation from the editable session input.</summary>
    private void StartTransformation(MainWindow window, InvocationSession session, bool isFreeInvocation = false, ActionDefinition? preparedAction = null)
    {
        if (string.IsNullOrWhiteSpace(session.InputText)) return;
        if (!isFreeInvocation) session.UseStandardActionMode();
        ActionDefinition? action = preparedAction;
        if (action is null)
        {
            ConfigurationSnapshot configuration = UserConfiguration.LoadConfiguration();
            action = new ActionLoader(configuration.Profiles.Select(profile => profile.Id), actionsDirectory).Load()
                .FirstOrDefault(candidate => candidate.Id.Equals(session.ActionId, StringComparison.OrdinalIgnoreCase));
        }
        if (action is null)
        {
            window.ResetModelChoice();
            debugLog.Write("user-facing-failure", ("category", UserFacingFailure.Configuration));
            window.ShowFailure((string)FindResource("SelectedActionUnavailableMessage"));
            return;
        }

        if (!session.IsFreeMode && action.AskForUserInstructions && string.IsNullOrWhiteSpace(session.SupplementaryInstructions) && !TryCollectInstructions(window, session, action.UserInstructionsQuestion))
        {
            session.InvalidateResult();
            window.ShowFailure((string)FindResource("ConfigurationDowngradeCancelledMessage"));
            window.ResetModelChoice();
            return;
        }
        string inputSnapshot = session.InputText;
        string? instructionsSnapshot = session.SupplementaryInstructions;
        int generation = session.StartNewGeneration();
        window.ShowTransforming((string)FindResource("TransformingMessage"));
        _ = TransformAsync(session, window, inputSnapshot, action, instructionsSnapshot, generation);
    }

    private static TextTransformationSettings CreateTransformationSettings(ModelProfile profile, ConnectionDefinition connection)
    {
        int contextSize = profile.ProviderOptions.TryGetValue("num_ctx", out object? value) && int.TryParse(value?.ToString(), out int parsed) ? parsed : 8192;
        ThinkingMode thinking = profile.ProviderOptions.TryGetValue("think", out object? think) && Enum.TryParse(think?.ToString(), true, out ThinkingMode parsedThinking) ? parsedThinking : ThinkingMode.Off;
        return new TextTransformationSettings(connection.Endpoint, profile.Model, profile.Temperature, profile.Timeout, contextSize, thinking);
    }

    private async Task OfferProviderFailureDowngradeAsync(InvocationSession session, MainWindow window, string inputText, ActionDefinition action, string? supplementaryInstructions, ProfileResolver resolver, ProfileResolution usedResolution, string providerFailure, int generation)
    {
        if (session.RunningProfileId is not null)
        {
            window.ShowFailure(providerFailure);
            return;
        }
        if (usedResolution.Connection is null)
        {
            window.ShowFailure(providerFailure);
            return;
        }

        ProfileResolution downgrade = resolver.OfferDowngradeAfterProviderFailure(usedResolution.Connection.Category, providerFailure);
        if (downgrade.Kind == ProfileResolutionKind.UserConfirmationRequired && ConfirmDowngrade(window, downgrade.Status))
        {
            await TransformWithResolutionAsync(session, window, inputText, action, supplementaryInstructions, resolver, downgrade, generation);
            return;
        }

        window.ShowFailure(downgrade.Kind == ProfileResolutionKind.Failed ? downgrade.Status : providerFailure);
    }

    private static bool ConfirmDowngrade(Window owner, string message) =>
        MessageBox.Show(owner, message, (string)Current.FindResource("ProductName"), MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    /// <summary>Resolves account-specific status keys without moving localization into Core.</summary>
    private static string LocalizeResolutionStatus(string status)
    {
        foreach (string key in new[] { "OpenAiReconnect", "OpenAiPermissionMissing", "OpenAiUnsupportedOptions" })
            status = status.Replace(key, UiStrings.Get(key), StringComparison.Ordinal);
        return status;
    }

    /// <summary>Opens the optional per-invocation instructions editor without changing action data.</summary>
    private void EditInstructions(MainWindow window, InvocationSession session) => TryCollectInstructions(window, session);

    /// <summary>Prepares the existing window for a separate manual transformation.</summary>
    private static void ResetSession(MainWindow window, InvocationSession session) => window.ResetForNewInput();

    /// <summary>Runs one isolated user message without an action prompt or supplementary instructions.</summary>
    private void StartFreeTransformation(MainWindow window, InvocationSession session)
    {
        var dialog = new FreeWindow { Owner = window };
        if (dialog.ShowDialog() != true) return;
        window.SetFreeInput(dialog.Input);
        StartTransformation(window, session, isFreeInvocation: true);
    }

    private static bool TryCollectInstructions(MainWindow owner, InvocationSession session, string? question = null)
    {
        var dialog = new InstructionsWindow(session.SupplementaryInstructions, question) { Owner = owner };
        if (dialog.ShowDialog() != true) return false;
        session.SupplementaryInstructions = dialog.Instructions;
        return true;
    }

    private void CopyResult(MainWindow window, InvocationSession session)
    {
        if (!TryCopyToClipboard(session.OutputText, window)) return;
        resultActions.Copy();
        session.State = InvocationState.Copied;
        window.Close();
    }

    private void ReplaceOutput(MainWindow window, InvocationSession session)
    {
        if (!TryCopyToClipboard(session.OutputText, window)) return;

        ReplaceResult outcome = resultActions.TryReplace(session.SourceWindow);
        debugLog.Write("replace-completed", ("outcomeCode", (int)outcome));
        if (outcome == ReplaceResult.Replaced)
        {
            session.State = InvocationState.Replaced;
            window.Close();
            return;
        }

        window.ShowFailure((string)FindResource(outcome switch
        {
            ReplaceResult.InvalidTarget => "InvalidTargetError",
            ReplaceResult.FocusFailed => "FocusFailedError",
            ReplaceResult.ModifiersStillPressed => "ModifiersPressedError",
            ReplaceResult.PasteFailed => "PasteFailedError",
            _ => "PasteFailedError"
        }));
        debugLog.Write("user-facing-failure", ("category", outcome is ReplaceResult.InvalidTarget or ReplaceResult.FocusFailed ? UserFacingFailure.SourceWindow : UserFacingFailure.Paste));
    }

    private bool TryCopyToClipboard(string? text, MainWindow window)
    {
        if (string.IsNullOrEmpty(text)) return false;
        try
        {
            Clipboard.SetText(text);
            return true;
        }
        catch (Exception)
        {
            debugLog.Write("clipboard-write-failed");
            debugLog.Write("user-facing-failure", ("category", UserFacingFailure.Clipboard));
            window.ShowFailure((string)FindResource("ClipboardWriteError"));
            return false;
        }
    }

    private void ShowTrayMenu()
    {
        if (updateWindow is not null)
        {
            updateWindow.Activate();
            return;
        }

        string Label(string key) => (string)FindResource(key);
        var itemStyle = (Style)FindResource("TrayMenuItemStyle");
        var separatorStyle = (Style)FindResource("TraySeparatorStyle");
        var menu = new ContextMenu
        {
            Placement = PlacementMode.MousePoint,
            Style = (Style)FindResource("TrayContextMenuStyle")
        };
        var toggle = new MenuItem { Header = Label(enabled ? "EnabledLabel" : "DisabledLabel"), Style = itemStyle };
        toggle.Click += (_, _) => enabled = !enabled;
        var settings = new MenuItem { Header = Label("SettingsLabel"), Style = itemStyle };
        settings.Click += (_, _) => ShowSettings();
        var actions = new MenuItem { Header = Label("ActionsLabel"), Style = itemStyle };
        actions.Click += (_, _) => ShowActions();
        var translationReview = new MenuItem { Header = Label("TranslationReviewLabel"), Style = itemStyle };
        translationReview.Click += (_, _) => ShowTranslationReview();
        var open = new MenuItem { Header = Label("OpenLabel"), Style = itemStyle };
        open.Click += (_, _) => _ = CaptureWithFeedbackAsync(0);
        var about = new MenuItem { Header = Label("AboutLabel"), Style = itemStyle };
        about.Click += (_, _) => ShowAbout();
        var updates = new MenuItem { Header = Label("UpdateCheckLabel"), Style = itemStyle };
        updates.Click += (_, _) => ShowUpdates();
        var exit = new MenuItem { Header = Label("ExitLabel"), Style = itemStyle };
        exit.Click += (_, _) => Shutdown();
        menu.Items.Add(toggle);
        menu.Items.Add(new Separator { Style = separatorStyle });
        menu.Items.Add(open);
        menu.Items.Add(actions);
        menu.Items.Add(translationReview);
        menu.Items.Add(settings);
        menu.Items.Add(about);
        menu.Items.Add(updates);
        menu.Items.Add(new Separator { Style = separatorStyle });
        menu.Items.Add(exit);
        menu.IsOpen = true;
    }

    private void ShowUpdates()
    {
        var viewModel = new UpdateViewModel(FindResource,
            () => !Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished);
        var window = new UpdateWindow(viewModel, checkOnOpen: true);
        if (Windows.OfType<Window>().FirstOrDefault(candidate => candidate.IsActive) is { } owner)
            window.Owner = owner;

        updateWindow = window;
        try
        {
            if (window.ShowDialog() == true) Shutdown();
        }
        finally
        {
            updateWindow = null;
        }
    }

    private void ShowSettings()
    {
        if (settingsWindow is { IsVisible: true })
        {
            settingsWindow.ActivateForUserInput();
            return;
        }

        if (startupNoticeWindow is not null || aboutWindow is not null) return;

        settingsWindow = new SettingsWindow();
        settingsWindow.FullLogActivityChanged += active => sessionWindow?.SetFullLogActive(active);
        settingsWindow.UiTranslationGenerated += (_, args) => ApplyCachedLocale(args.Language, args.PreferEnglishUi);
        settingsWindow.SettingsSaved += (_, _) =>
        {
            ConfigureDebugLog();
            ScheduleStartupWarmup();
            ConfigureKeyboardHook(UserConfiguration.LoadConfiguration());
            ApplyCachedLocale(UserConfiguration.LoadConfiguration().UserLanguage, UserConfiguration.LoadLocalizationPreferences().PreferEnglishUi);
            if (localeFallbackNotice is not null) tray?.ShowInfo(localeFallbackNotice);
            sessionWindow?.SetFullLogActive(UserConfiguration.LoadDebugMode() && UserConfiguration.LoadFullDebugMode());
            sessionWindow?.RefreshModelChoices();
        };
        settingsWindow.Closed += (_, _) =>
        {
            sessionWindow?.SetFullLogActive(UserConfiguration.LoadDebugMode() && UserConfiguration.LoadFullDebugMode());
            settingsWindow = null;
        };
        settingsWindow.ShowDialog();
    }

    private void ShowAbout()
    {
        if (aboutWindow is { IsVisible: true })
        {
            aboutWindow.ActivateForUserInput();
            return;
        }

        if (settingsWindow is not null || startupNoticeWindow is not null) return;

        aboutWindow = new AboutWindow();
        aboutWindow.Closed += (_, _) => aboutWindow = null;
        aboutWindow.ShowDialog();
    }

    private void ShowActions()
    {
        if (actionsWindow is { IsVisible: true }) { actionsWindow.ActivateForUserInput(); return; }
        void ReloadSessionActions()
        {
            if (sessionWindow is null) return;
            ConfigurationSnapshot configuration = UserConfiguration.LoadConfiguration();
            sessionWindow.ReloadActions(new ActionLoader(configuration.Profiles.Select(profile => profile.Id), actionsDirectory).Load());
        }

        actionsWindow = new ActionsWindow();
        actionsWindow.ActionsChanged += (_, _) => ReloadSessionActions();
        actionsWindow.Closed += (_, _) =>
        {
            ReloadSessionActions();
            actionsWindow = null;
        };
        actionsWindow.Show();
        actionsWindow.ActivateForUserInput();
    }

    /// <summary>Opens the local correction editor for the configured UI language.</summary>
    private void ShowTranslationReview()
    {
        if (translationReviewWindow is { IsVisible: true }) { translationReviewWindow.Activate(); return; }
        string language = UserConfiguration.LoadConfiguration().UserLanguage;
        translationReviewWindow = new TranslationReviewWindow(language);
        translationReviewWindow.TranslationsChanged += (_, _) =>
        {
            ConfigurationSnapshot configuration = UserConfiguration.LoadConfiguration();
            ApplyCachedLocale(configuration.UserLanguage, UserConfiguration.LoadLocalizationPreferences().PreferEnglishUi);
        };
        translationReviewWindow.Closed += (_, _) => translationReviewWindow = null;
        translationReviewWindow.Show();
        translationReviewWindow.Activate();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        startupWarmupCancellation?.Cancel();
        startupWarmupCancellation?.Dispose();
        debugLog.Write("application-stopped");
        debugLog.Dispose();
        hook?.Dispose();
        tray?.Dispose();
        instanceMutex?.ReleaseMutex();
        instanceMutex?.Dispose();
        base.OnExit(e);
    }

    private void ConfigureDebugLog()
    {
        debugLog.Dispose();
        debugLog = DebugSessionLog.Start(UserConfiguration.LoadDebugMode(), UserConfiguration.LoadFullDebugMode(), UserConfiguration.GetLocalUserDataDirectory());
    }

    /// <summary>Replaces the global hook only after a complete valid shortcut configuration is saved.</summary>
    private void ConfigureKeyboardHook(ConfigurationSnapshot configuration)
    {
        KeyboardHook? previous = hook;
        var replacement = new KeyboardHook(configuration.NormalShortcut, configuration.TranslationShortcut);
        replacement.Diagnostic += diagnostic => Dispatcher.BeginInvoke(new Action(() => debugLog.Write(diagnostic.Stage,
            ("virtualKey", diagnostic.VirtualKey), ("scanCode", diagnostic.ScanCode), ("flags", diagnostic.Flags),
            ("inputTime", diagnostic.InputTime),
            ("observedModifiers", diagnostic.ObservedModifiers), ("windowsModifiers", diagnostic.WindowsModifiers),
            ("verifiedModifiers", diagnostic.VerifiedModifiers), ("leftCtrlDown", diagnostic.LeftCtrlDown),
            ("rightCtrlDown", diagnostic.RightCtrlDown))));
        replacement.Triggered += (source, clipboardSequence, shortcut) => Dispatcher.BeginInvoke(new Action(() => _ = CaptureWithFeedbackAsync(source, clipboardSequence, shortcut)));
        hook = replacement;
        previous?.Dispose();
    }

    /// <summary>Applies only a fully validated cached locale; English remains active for every failure path.</summary>
    private void ApplyCachedLocale(string language, bool preferEnglishUi)
    {
        var catalog = new LocalizationCatalog(EnglishStringCatalog.Values);
        string cachePath = Path.Combine(UserConfiguration.GetUserDataDirectory(), "locales", language + ".json");
        bool useEnglish = preferEnglishUi || language.Equals("en", StringComparison.OrdinalIgnoreCase);
        LocaleCatalogLoadResult result = useEnglish
            ? new LocaleCatalogLoadResult(EnglishStringCatalog.Values, LocaleCatalogLoadStatus.Loaded)
            : catalog.Load(cachePath);
        isUiTranslationRequired = !preferEnglishUi
            && !language.Equals("en", StringComparison.OrdinalIgnoreCase)
            && result.Status != LocaleCatalogLoadStatus.Loaded;
        string localesDirectory = Path.Combine(UserConfiguration.GetUserDataDirectory(), "locales");
        IReadOnlyDictionary<string, string> values = !useEnglish && result.Status == LocaleCatalogLoadStatus.Loaded
            ? new LanguagePackService(catalog).ApplyOverrides(result.Values, LanguagePackService.GetOverridesPath(localesDirectory, language))
            : result.Values;
        foreach ((string key, string value) in values) Resources[key] = value;
        BuiltInActionCatalog.DisplayNameResolver = id => UiStrings.TryGet($"Action.{id}");
        localeFallbackNotice = result.Status switch
        {
            LocaleCatalogLoadStatus.Stale => (string)FindResource("LocaleCacheStaleFallbackMessage"),
            LocaleCatalogLoadStatus.Invalid => (string)FindResource("LocaleCacheInvalidFallbackMessage"),
            LocaleCatalogLoadStatus.Unreadable => (string)FindResource("LocaleCacheUnreadableFallbackMessage"),
            _ => null
        };
        sessionWindow?.RefreshLocalizedActionLabels();
        sessionWindow?.SetUiTranslationRequired(isUiTranslationRequired);
        actionsWindow?.RefreshLocalizedLabels();
    }

    /// <summary>Returns a short model-generated recovery suggestion when an eligible Ollama profile is available.</summary>
    private async Task<string> GetRecoveryMessageAsync(UserFacingFailure failure, string? context = null)
    {
        string fallback = UserFacingErrorMapper.GetMessage(failure);
        debugLog.Write("user-facing-failure", ("category", failure));
        string prefix = string.IsNullOrWhiteSpace(context) ? fallback : $"{context} {fallback}";
        if (!TryGetGuidanceSettings(out TextTransformationSettings? settings, out ConnectionCategory category) || settings is null) return prefix;

        try
        {
            const string instruction = "Give one brief, practical recovery step for this TextAid problem category. Do not request, repeat, or infer user text, secrets, API keys, endpoints, prompts, or exception details. Return one sentence only.";
            var service = new MafTextTransformationService((requestSettings, token) =>
                ollamaChatClientFactory.CreateAsync(requestSettings.Endpoint, requestSettings.Model, requestSettings.Timeout, category, token));
            string guidance = await service.TransformAsync(
                new TextTransformationRequest(failure.ToString(), instruction, settings),
                CancellationToken.None);
            string singleSentence = guidance.ReplaceLineEndings(" ").Trim();
            if (singleSentence.Length > 240) singleSentence = singleSentence[..240].TrimEnd() + "…";
            debugLog.Write("recovery-guidance-generated", ("failure", failure));
            return string.IsNullOrWhiteSpace(singleSentence) ? prefix : $"{prefix} Suggested next step: {singleSentence}";
        }
        catch (Exception exception)
        {
            debugLog.WriteException("recovery-guidance", exception);
            return prefix;
        }
    }

    /// <summary>Selects the active local Ollama configuration, or the sole active Ollama configuration, for recovery guidance.</summary>
    private static bool TryGetGuidanceSettings(out TextTransformationSettings? settings, out ConnectionCategory category)
    {
        settings = null;
        category = ConnectionCategory.ThisDeviceOnly;
        try
        {
            ConfigurationSnapshot configuration = UserConfiguration.LoadConfiguration();
            var candidates = configuration.Connections
                .Where(connection => connection.IsEnabled && connection.Provider.Equals("ollama", StringComparison.OrdinalIgnoreCase))
                .Select(connection => new { Connection = connection, Profile = configuration.Profiles.FirstOrDefault(profile => profile.ConnectionId.Equals(connection.Id, StringComparison.OrdinalIgnoreCase)) })
                .Where(candidate => candidate.Profile is not null && !string.IsNullOrWhiteSpace(candidate.Profile.Model) && Uri.TryCreate(candidate.Connection.Endpoint, UriKind.Absolute, out _))
                .ToArray();
            var selected = candidates.FirstOrDefault(candidate => candidate.Connection.Category == ConnectionCategory.ThisDeviceOnly)
                ?? (candidates.Length == 1 ? candidates[0] : null);
            if (selected is null || selected.Profile is null) return false;
            category = selected.Connection.Category;
            settings = CreateTransformationSettings(selected.Profile, selected.Connection);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
