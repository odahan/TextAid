using System.Windows.Threading;
using TextAid.App.ViewModels;
using TextAid.Core;

namespace TextAid.Platform.Windows.Tests;

public sealed class InputLanguageViewModelTests
{
    [Theory]
    [InlineData("translate", "en", "fr")]
    [InlineData("translate", "fr", "en")]
    [InlineData(null, "en", "fr")]
    [InlineData(null, "fr", "en")]
    public async Task UndeterminedSource_OffersBothDirectionsAndStartsOneTranslation(string? action, string from, string to)
    {
        using var session = new InvocationSession(123, "pain");
        int requests = 0;
        var vm = CreateSession(session, () => requests++, action);
        Assert.False(vm.ShowTranslationChoices);
        if (action is not null)
        {
            session.NextProfileId = "specific";
            session.StartNewGeneration();
            vm.ShowTransforming("Detecting");
        }

        string? language = await session.DetectInputLanguageAsync((_, _) => Task.FromResult<string?>(null));
        if (action is not null)
        {
            Assert.False(vm.TryResolveTranslationDestination(language));
            Assert.Equal("specific", session.NextProfileId);
        }
        Assert.Equal(InvocationState.Ready, session.State);
        Assert.True(vm.ShowTranslationChoices);
        Assert.Equal(action is null, vm.ProcessCommand.CanExecute(null));
        Assert.False(vm.CanUseResult);
        Assert.False(vm.CanReplaceResult);
        Assert.Equal(new[] { "English → French", "French → English" }, vm.TranslationDirections.Select(direction => direction.Label));
        TranslationDirection direction = vm.TranslationDirections.Single(choice => choice.Source.Code == from);
        Assert.True(vm.TranslateFromCommand.CanExecute(direction.Source.Code));
        vm.TranslateFromCommand.Execute(direction.Source.Code);
        Assert.Equal(1, requests);
        Assert.Equal("translate", vm.SelectedAction?.Id);
        Assert.Equal(from, vm.SelectedInputLanguage);
        Assert.False(vm.ShowTranslationChoices);
        Assert.False(vm.TranslateFromCommand.CanExecute(from));
        Assert.True(vm.TryResolveTranslationDestination(await session.DetectInputLanguageAsync((_, _) => throw new InvalidOperationException())));
        Assert.Equal(to, vm.SelectedOutputLanguage);
        Assert.Equal(direction.Destination.Code, vm.SelectedOutputLanguage);
        Assert.Equal("pain", session.InputText);
    }

    [Fact]
    public async Task UndeterminedChooseCapture_AllowsAnExplicitOutputWithoutRunningTheDefaultAction()
    {
        using var session = new InvocationSession(0, "pain");
        int requests = 0;
        var vm = CreateSession(session, () => requests++, null);
        Assert.NotEqual("translate", vm.SelectedAction?.Id);
        await session.DetectInputLanguageAsync((_, _) => Task.FromResult<string?>(null));
        vm.SelectedOutputLanguage = "de";
        Assert.Equal("translate", vm.SelectedAction?.Id);
        Assert.Equal("de", vm.SelectedOutputLanguage);
        Assert.False(vm.ShowTranslationChoices);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task RestoringUncertainDetection_ReturnsToTheChoicesWithoutProcessingAgain()
    {
        using var session = new InvocationSession(0, "pain");
        int requests = 0;
        var vm = CreateSession(session, () => requests++);
        await session.DetectInputLanguageAsync((_, _) => Task.FromResult<string?>(null));
        vm.SelectedInputLanguage = "en";
        Assert.True(vm.TryResolveTranslationDestination("en"));
        Assert.True(session.TryCompleteGeneration(session.StartNewGeneration(), "douleur", "fr"));
        vm.ShowResult("douleur");
        vm.SelectedInputLanguage = "Auto";
        Assert.True(vm.ShowTranslationChoices);
        Assert.False(vm.CanUseResult);
        Assert.Equal(1, requests);
        vm.SelectedOutputLanguage = "de";
        Assert.False(vm.ShowTranslationChoices);
        Assert.True(vm.TryResolveTranslationDestination(null));
        Assert.Equal(2, requests);
        Assert.Equal("de", vm.SelectedOutputLanguage);
    }

    [Fact]
    public void CorrectingAnInFlightTranslation_KeepsThePinnedProviderAndRejectsLateResults()
    {
        using var session = new InvocationSession(123, "pain");
        var vm = CreateSession(session, () => session.StartNewGeneration());
        session.NextProfileId = "specific";
        int firstGeneration = session.StartNewGeneration();
        vm.ShowTransforming("Detecting");
        Assert.True(vm.CanSelectInputLanguage);
        vm.SelectedInputLanguage = "fr";
        Assert.Equal("specific", session.RunningProfileId);
        Assert.False(session.TryCompleteGeneration(firstGeneration, "late"));
        Assert.True(session.TryCompleteGeneration(session.Generation, "bread", "en"));
    }

    [Fact]
    public async Task ManualCorrection_ReroutesTheTranslationAndKeepsAnExplicitOutput()
    {
        using var session = new InvocationSession(123, "pain");
        int requests = 0;
        var vm = CreateSession(session, () => requests++);
        string? detected = await session.DetectInputLanguageAsync((_, _) => Task.FromResult<string?>("fr"));
        Assert.True(vm.TryResolveTranslationDestination(detected));
        Assert.True(session.TryCompleteGeneration(session.StartNewGeneration(), "bread", "en"));
        vm.ShowResult("bread");
        Assert.Equal("en", vm.SelectedOutputLanguage);
        Assert.True(vm.CanSelectInputLanguage);
        vm.SelectedInputLanguage = "en";
        Assert.Equal(1, requests);
        Assert.False(vm.CanUseResult);
        Assert.True(vm.TryResolveTranslationDestination(session.ManualInputLanguage?.Code));
        Assert.Equal("fr", vm.SelectedOutputLanguage);

        vm.SelectedOutputLanguage = "de";
        vm.SelectedInputLanguage = "fr";
        Assert.Equal(3, requests);
        Assert.True(vm.TryResolveTranslationDestination(session.ManualInputLanguage?.Code));
        Assert.Equal("de", vm.SelectedOutputLanguage);
        vm.InputText = "two words";
        Assert.Equal("Auto", vm.SelectedInputLanguage);
        Assert.Equal("de", vm.SelectedOutputLanguage);
        Assert.False(vm.ShowTranslationChoices);
        Assert.Equal(3, requests);
    }

    [Fact]
    public async Task OtherLanguage_UsesCurrentPreferencesWithoutDuplicatesOrExtraProcessing()
    {
        using var session = new InvocationSession(0, "ciao");
        int requests = 0;
        var vm = CreateSession(session, () => requests++);
        vm.RefreshModelChoices(Configuration("de", "es"), []);
        Assert.Equal(new[] { "Auto", "es", "de" }, vm.InputLanguages.Take(3).Select(language => language.Code));
        Assert.Equal(LanguageCatalog.Supported.Count + 1, vm.InputLanguages.Select(language => language.Code).Distinct().Count());
        Assert.Equal("Spanish → German", vm.TranslationDirections[0].Label);
        await session.DetectInputLanguageAsync((_, _) => Task.FromResult<string?>(null));
        vm.SelectedInputLanguage = "it";
        Assert.True(vm.TryResolveTranslationDestination(session.ManualInputLanguage?.Code));
        Assert.Equal("de", vm.SelectedOutputLanguage);
        vm.RefreshLocalizedActionLabels();
        vm.RefreshModelChoices(Configuration("fr", "fr-FR"), []);
        Assert.Empty(vm.TranslationDirections);
        Assert.Equal("it", vm.SelectedInputLanguage);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task LanguagePrompt_DoesNotObscureProviderErrorsOtherActionsOrFreeInput()
    {
        using var session = new InvocationSession(0, "test");
        int requests = 0;
        var vm = CreateSession(session, () => requests++);
        await Assert.ThrowsAsync<HttpRequestException>(() => session.DetectInputLanguageAsync((_, _) => throw new HttpRequestException()));
        vm.ShowFailure("Provider unavailable");
        Assert.Equal("Provider unavailable", vm.Status);
        Assert.False(vm.ShowTranslationChoices);

        vm.InputText = "pain";
        vm.SelectedAction = vm.Actions.Single(action => action.Id == "correct");
        await session.DetectInputLanguageAsync((_, _) => Task.FromResult<string?>(null));
        Assert.False(vm.ShowTranslationChoices);
        vm.SelectedInputLanguage = "fr";
        Assert.Equal("correct", vm.SelectedAction.Id);
        Assert.Equal(0, requests);
        vm.SetFreeInput("pain");
        Assert.False(vm.ShowTranslationChoices);
        Assert.Equal("Auto", vm.SelectedInputLanguage);
    }

    private static MainViewModel CreateSession(InvocationSession session, Action process, string? action = "translate")
    {
        var vm = new MainViewModel(session, () => { }, () => { }, process, () => { }, () => { }, () => { }, () => { }, false);
        vm.RefreshModelChoices(Configuration("fr", "en"), []);
        var actions = BuiltInActionCatalog.Create().OrderBy(item => item.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        vm.CompleteCapture(session.InputText, actions, [], action, "Ready", false);
        return vm;
    }

    private static ConfigurationSnapshot Configuration(string user, string preferred) =>
        new(1, [], [], user, preferred, "Ctrl+C+C", "Ctrl+C+T");

    [Fact]
    public void BackgroundDetection_KeepsTheUiResponsiveAndPublishesItsResultOnTheUiThread()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                using var session = new InvocationSession(0, "Captured text");
                var viewModel = new MainViewModel(session,
                    () => { }, () => { }, () => { }, () => { }, () => { }, () => { }, () => { }, false);
                viewModel.CompleteCapture("Captured text", BuiltInActionCatalog.Create(), [], null, "Ready", failed: false);
                var providerResponse = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                bool uiTurnRan = false;
                bool updateOnUi = false;
                viewModel.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(MainViewModel.DetectedLanguageName) && session.IsInputLanguageDetectionComplete)
                    {
                        updateOnUi = dispatcher.CheckAccess();
                    }
                };
                Task<string?> detection = session.DetectInputLanguageAsync((_, token) => Task.Run(async () =>
                {
                    Assert.False(dispatcher.CheckAccess());
                    return await providerResponse.Task.WaitAsync(token);
                }, token));
                Assert.False(detection.IsCompleted);
                Assert.True(viewModel.CanProcess);

                var frame = new DispatcherFrame();
                dispatcher.BeginInvoke(() =>
                {
                    uiTurnRan = true;
                    providerResponse.SetResult("sv");
                });
                detection.ContinueWith(_ => dispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.Default);
                Dispatcher.PushFrame(frame);

                Assert.Equal("sv", detection.GetAwaiter().GetResult());
                Assert.True(uiTurnRan);
                Assert.True(updateOnUi);
                Assert.Equal("Swedish", viewModel.DetectedLanguageName);
                session.SetInputText("Changed text");
                Assert.Equal(string.Empty, viewModel.DetectedLanguageName);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "The UI test did not finish.");
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
