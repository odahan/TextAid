using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using System.Globalization;
using TextAid.Core;
using TextAid.App.Localization;

namespace TextAid.App.ViewModels;

/// <summary>Exposes one short-lived result transaction to the session window.</summary>
public sealed class MainViewModel : ObservableObject
{
    private const string AutomaticInput = "Auto";
    private string inputText;
    private ActionDefinition? selectedAction;
    private readonly Action processPreset;
    private bool isChoosingAction;
    private LanguageOption userLanguage = LanguageCatalog.Get("en");
    private LanguageOption preferredLanguage = LanguageCatalog.Get("fr");
    private bool isFullLogActive;
    private bool isUiTranslationRequired;
    private ConnectionCategory? activeConnectionCategory;
    private IReadOnlyList<LanguageOption> outputLanguages = CreateOutputLanguages();
    private string detectedLanguageName = string.Empty;
    private string? partialOutput;
    private string? activeProvider;
    private string? activeModel;
    private SessionModelChoice? selectedModelChoice;

    public MainViewModel(InvocationSession session, Action replace, Action copy, Action process, Action instructions, Action reset, Action free, Action close, bool isUiTranslationRequired)
    {
        Session = session;
        Session.LanguageDetectionChanged += (_, _) => UpdateDetectedLanguage();
        inputText = session.InputText;
        Actions = [];
        Presets = new ObservableCollection<ActionPreset>(Enumerable.Range(1, 4).Select(slot => new ActionPreset(slot, null)));
        this.isUiTranslationRequired = isUiTranslationRequired;
        processPreset = process;
        ReplaceCommand = new RelayCommand(replace, () => CanReplaceResult);
        CopyCommand = new RelayCommand(copy, () => CanUseResult);
        TransferResultCommand = new RelayCommand(TransferResult, () => CanUseResult);
        ProcessCommand = new RelayCommand(process, () => CanProcess);
        InstructionsCommand = new RelayCommand(instructions, () => CanEditSession);
        NewCommand = new RelayCommand(reset, () => CanEditSession);
        FreeCommand = new RelayCommand(free, () => CanEditSession);
        CancelCommand = new RelayCommand(close);
        SelectPresetCommand = new RelayCommand<ActionPreset>(SelectPreset, preset => preset?.Action is not null && CanEditSession);
        TranslateFromCommand = new RelayCommand<string>(TranslateFrom, code => ShowTranslationChoices && LanguageCatalog.IsSupported(code));
        RefreshInputLanguages();
        UpdateDetectedLanguage();
    }

    /// <summary>Applies the prepared capture and enables the session controls.</summary>
    public void CompleteCapture(string input, IReadOnlyList<ActionDefinition> actions, IReadOnlyList<string> presetActionIds,
        string? preferredActionId, string status, bool failed)
    {
        ReloadActions(actions, preferredActionId);
        foreach (ActionPreset preset in Presets)
            preset.Action = FindAction(presetActionIds.ElementAtOrDefault(preset.Slot - 1));

        Session.CompleteCapture(input, failed);
        inputText = input;
        isChoosingAction = preferredActionId is null;
        Status = status;
        OnPropertyChanged(nameof(InputText));
        OnPropertyChanged(nameof(IsSessionPrepared));
        NotifyRequestChanged();
    }

    /// <summary>Indicates that the capture has finished and the session controls can be used.</summary>
    public bool IsSessionPrepared => Session.State != InvocationState.Captured;

    private bool CanEditSession => IsSessionPrepared && !IsTransforming;

    public InvocationSession Session { get; }
    public ObservableCollection<ActionDefinition> Actions { get; }
    /// <summary>Gets the configured profiles and neutral Default entry for this session.</summary>
    public ObservableCollection<SessionModelChoice> ModelChoices { get; } = [];
    public bool ShowModelSelector => ModelChoices.Count > 2;
    public bool CanSelectModel => CanEditSession;
    public SessionModelChoice? SelectedModelChoice
    {
        get => selectedModelChoice;
        set
        {
            if (IsTransforming || !SetProperty(ref selectedModelChoice, value)) return;
            Session.NextProfileId = value?.ProfileId;
            Session.CancelInputLanguageDetection();
            UpdateDetectedLanguage();
        }
    }

    /// <summary>Applies the current language preferences and refreshes profile choices without a network request.</summary>
    public void RefreshModelChoices(ConfigurationSnapshot configuration, IReadOnlyList<ModelProfile> selectableProfiles)
    {
        userLanguage = LanguageCatalog.Get(configuration.UserLanguage);
        preferredLanguage = LanguageCatalog.Get(configuration.PreferredTranslationLanguage);
        RefreshInputLanguages();
        string? previous = selectedModelChoice?.ProfileId;
        bool wasVisible = ShowModelSelector;
        ModelChoices.Clear();
        ModelChoices.Add(new(null, UiStrings.Get("DefaultModelChoice")));
        foreach (ModelProfile profile in selectableProfiles)
        {
            ConnectionDefinition connection = configuration.Connections.Single(connection => connection.Id == profile.ConnectionId);
            string type = connection.Provider == "openai-account" ? UiStrings.Get("OpenAiSignInLabel") : connection.Category switch
            {
                ConnectionCategory.ThisDeviceOnly => UiStrings.Get("ThisDeviceOnlyTabLabel"),
                ConnectionCategory.OnPremises => UiStrings.Get("OnPremisesTabLabel"),
                _ => UiStrings.Get("ApiKeyConnectionLabel")
            };
            ModelChoices.Add(new(profile.Id, $"{type} · {profile.Model} ({profile.Id})"));
        }
        selectedModelChoice = ShowModelSelector && wasVisible ? ModelChoices.FirstOrDefault(choice => choice.ProfileId == previous) ?? ModelChoices[0] : ModelChoices[0];
        Session.NextProfileId = selectedModelChoice.ProfileId;
        OnPropertyChanged(nameof(SelectedModelChoice));
        OnPropertyChanged(nameof(ShowModelSelector));
        if (IsTransforming && Session.RunningProfileId is string pinned && !ModelChoices.Any(choice => choice.ProfileId == pinned))
        {
            Session.InvalidateResult();
            ShowFailure(UiStrings.Get("ModelChoiceUnavailable"));
        }
    }

    /// <summary>Resets the unused selection without invalidating a successful result or provider indicator.</summary>
    public void ResetModelChoice()
    {
        Session.NextProfileId = null;
        selectedModelChoice = ModelChoices.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedModelChoice));
    }

    private void TransferResult()
    {
        if (!Session.TransferResultToInput()) return;
        isChoosingAction = false;
        partialOutput = null;
        inputText = Session.InputText;
        Status = UiStrings.Get("TransferredResultMessage");
        OnPropertyChanged(nameof(InputText));
        OnPropertyChanged(nameof(SelectedOutputLanguage));
        NotifyRequestChanged();
    }

    /// <summary>Lists automatic detection and the two configured languages before all other sources.</summary>
    public IReadOnlyList<LanguageOption> InputLanguages { get; private set; } = [];

    /// <summary>Offers both directions for distinct language preferences.</summary>
    public IReadOnlyList<TranslationDirection> TranslationDirections { get; private set; } = [];

    /// <summary>Displays the current identification without restricting automatic detection to the manual catalog.</summary>
    public string AutomaticInputLabel => Session.DetectedInputLanguage is not null
        ? UiStrings.Get("DetectedInputLanguageFormat").Replace("{0}", DetectedLanguageName, StringComparison.Ordinal)
        : string.IsNullOrEmpty(DetectedLanguageName) ? UiStrings.Get("AutomaticInputLanguageLabel") : DetectedLanguageName;

    public bool CanSelectInputLanguage => IsSessionPrepared && !string.IsNullOrWhiteSpace(InputText)
        && (!IsTransforming || (SelectedAction?.IsReserved == true && !Session.IsFreeMode));

    private bool CanTranslateFromSource => !Session.IsFreeMode && (isChoosingAction || SelectedAction?.IsReserved == true);

    /// <summary>Offers translation in an empty preview while choosing an action or waiting for a source.</summary>
    public bool ShowTranslationChoices => Session.State == InvocationState.Ready && CanTranslateFromSource && Session.IsInputLanguageUndetermined
        && Session.OutputLanguage.Equals("Unchanged", StringComparison.OrdinalIgnoreCase);

    private bool WaitingForTranslationLanguage => ShowTranslationChoices && SelectedAction?.IsReserved == true;

    /// <summary>Applies an explicit source immediately for Translate, leaving other chosen actions under user control.</summary>
    public string SelectedInputLanguage
    {
        get => Session.ManualInputLanguage?.Code ?? AutomaticInput;
        set
        {
            if (!CanSelectInputLanguage || string.IsNullOrEmpty(value) || value == SelectedInputLanguage) return;
            if (CanTranslateFromSource && isChoosingAction) SelectedAction = FindAction("translate");
            Session.SetManualInputLanguage(value == AutomaticInput ? null : value);
            Status = UiStrings.Get("ReadyToProcessMessage");
            OnPropertyChanged(nameof(SelectedOutputLanguage));
            NotifyRequestChanged();
            if (CanTranslateFromSource && !WaitingForTranslationLanguage) processPreset();
        }
    }

    private void TranslateFrom(string? code)
    {
        if (ShowTranslationChoices && code is not null) SelectedInputLanguage = code;
    }

    private void RefreshInputLanguages()
    {
        string automatic = UiStrings.Get("AutomaticInputLanguageLabel");
        InputLanguages =
        [
            new LanguageOption(AutomaticInput, automatic, automatic, automatic),
            .. new[] { preferredLanguage, userLanguage }
                .Concat(LanguageCatalog.Supported.OrderBy(language => language.EnglishName, StringComparer.CurrentCultureIgnoreCase))
                .DistinctBy(language => language.Code)
        ];
        TranslationDirections = QuickTranslationRouting.Matches(userLanguage.Code, preferredLanguage.Code)
            ? []
            : [new(preferredLanguage, userLanguage), new(userLanguage, preferredLanguage)];
        OnPropertyChanged(nameof(InputLanguages));
        OnPropertyChanged(nameof(SelectedInputLanguage));
        OnPropertyChanged(nameof(TranslationDirections));
    }

    /// <summary>Resolves automatic routing or pauses the current translation for an explicit language choice.</summary>
    public bool TryResolveTranslationDestination(string? inputLanguage)
    {
        if (!Session.OutputLanguage.Equals("Unchanged", StringComparison.OrdinalIgnoreCase)) return true;
        if (inputLanguage is not null)
        {
            Session.SelectAutomaticTranslationDestination(inputLanguage, userLanguage.Code, preferredLanguage.Code);
            OnPropertyChanged(nameof(SelectedOutputLanguage));
            return true;
        }

        Session.InvalidateForLanguageChoice();
        partialOutput = null;
        Status = UiStrings.Get("ReadyToProcessMessage");
        NotifyRequestChanged();
        return false;
    }

    public IReadOnlyList<LanguageOption> OutputLanguages => outputLanguages;
    public string SelectedOutputLanguage
    {
        get => Session.OutputLanguage;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || string.Equals(Session.OutputLanguage, value, StringComparison.OrdinalIgnoreCase)) return;
            if (isChoosingAction && ShowTranslationChoices) SelectedAction = FindAction("translate");
            Session.OutputLanguage = value;
            OnPropertyChanged();
            NotifyLanguageChoicesChanged();
            if (!string.IsNullOrWhiteSpace(InputText) && SelectedAction is not null && !WaitingForTranslationLanguage) processPreset();
        }
    }
    public bool MarkdownOutputEnabled
    {
        get => Session.MarkdownOutputEnabled;
        set
        {
            if (Session.MarkdownOutputEnabled == value) return;
            Session.MarkdownOutputEnabled = value;
            OnPropertyChanged();
            if (!string.IsNullOrWhiteSpace(InputText) && SelectedAction is not null && !WaitingForTranslationLanguage) processPreset();
        }
    }
    public ObservableCollection<ActionPreset> Presets { get; }
    public ActionDefinition? SelectedAction
    {
        get => selectedAction;
        set
        {
            if (!SetProperty(ref selectedAction, value)) return;
            isChoosingAction = false;
            if (IsTransforming) ResetModelChoice();
            Session.InvalidateResult();
            Session.ActionId = value?.Id;
            if (Session.OutputLanguage == "Unchanged")
            {
                Session.OutputLanguage = value?.OutputLanguageDefault ?? "Unchanged";
                OnPropertyChanged(nameof(SelectedOutputLanguage));
            }
            NotifyRequestChanged();
        }
    }
    public string InputText
    {
        get => inputText;
        set
        {
            if (!SetProperty(ref inputText, value)) return;
            if (IsTransforming) ResetModelChoice();
            Session.SetInputText(value);
            OnPropertyChanged(nameof(SelectedOutputLanguage));
            NotifyRequestChanged();
        }
    }

    private void NotifyRequestChanged()
    {
        NotifyLanguageChoicesChanged();
        OnPropertyChanged(nameof(OutputText));
        OnPropertyChanged(nameof(IsTransforming));
        OnPropertyChanged(nameof(CanUseResult));
        OnPropertyChanged(nameof(CanReplaceResult));
        ReplaceCommand.NotifyCanExecuteChanged();
        CopyCommand.NotifyCanExecuteChanged();
        TransferResultCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanSelectModel));
        InstructionsCommand.NotifyCanExecuteChanged();
        NewCommand.NotifyCanExecuteChanged();
        FreeCommand.NotifyCanExecuteChanged();
        SelectPresetCommand.NotifyCanExecuteChanged();
    }

    private void NotifyLanguageChoicesChanged()
    {
        OnPropertyChanged(nameof(CanSelectInputLanguage));
        OnPropertyChanged(nameof(ShowTranslationChoices));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(CanProcess));
        ProcessCommand.NotifyCanExecuteChanged();
        TranslateFromCommand.NotifyCanExecuteChanged();
    }

    public string? OutputText => IsTransforming ? partialOutput : Session.OutputText;
    /// <summary>Gets the AI-detected language name or the current detection status.</summary>
    public string DetectedLanguageName
    {
        get => detectedLanguageName;
        private set => SetProperty(ref detectedLanguageName, value);
    }
    public string Status
    {
        get => WaitingForTranslationLanguage ? UiStrings.Get("InputLanguageUndeterminedMessage") : field;
        private set;
    } = string.Empty;
    public bool IsFullLogActive
    {
        get => isFullLogActive;
        private set => SetProperty(ref isFullLogActive, value);
    }
    public bool IsUiTranslationRequired
    {
        get => isUiTranslationRequired;
        private set => SetProperty(ref isUiTranslationRequired, value);
    }
    /// <summary>Gets whether an invocation has resolved a connection category for the visible provider indicator.</summary>
    public bool HasActiveConnection => activeConnectionCategory is not null;
    /// <summary>Gets the deployment category actually selected for the current invocation.</summary>
    public ConnectionCategory? ActiveConnectionCategory => activeConnectionCategory;
    /// <summary>Gets a compact recognizable symbol for the selected deployment category.</summary>
    public bool IsOpenAiAccountActive => activeProvider == "openai-account";
    public string ActiveConnectionSymbol => IsOpenAiAccountActive ? "✦" : activeConnectionCategory switch
    {
        ConnectionCategory.ThisDeviceOnly => "⌂",
        ConnectionCategory.OnPremises => "⌁",
        ConnectionCategory.External => "◎",
        _ => string.Empty
    };
    /// <summary>Gets accessible localized text describing the selected deployment category.</summary>
    public string ActiveConnectionLabel => $"{(IsOpenAiAccountActive ? UiStrings.Get("OpenAiSignInLabel") : CategoryLabel)} · {activeModel}";
    private string CategoryLabel => activeConnectionCategory switch
    {
        ConnectionCategory.ThisDeviceOnly => UiStrings.Get("ThisDeviceOnlyIndicatorLabel"),
        ConnectionCategory.OnPremises => UiStrings.Get("OnPremisesIndicatorLabel"),
        ConnectionCategory.External => UiStrings.Get("ApiKeyConnectionLabel"),
        _ => string.Empty
    };
    public string ActiveConnectionActivityLabel => activeConnectionCategory switch
    {
        ConnectionCategory.ThisDeviceOnly => UiStrings.Get("LocalModelWorkingLabel"),
        ConnectionCategory.OnPremises => UiStrings.Get("NetworkModelWorkingLabel"),
        ConnectionCategory.External => UiStrings.Get("ExternalModelWorkingLabel"),
        _ => UiStrings.Get("TransformingLabel")
    };
    public bool IsTransforming => Session.State == InvocationState.Transforming;
    public bool CanUseResult => Session.HasCurrentResult;
    public bool CanReplaceResult => CanUseResult && Session.SourceWindow != 0;
    public bool CanProcess => CanEditSession && !string.IsNullOrWhiteSpace(InputText) && SelectedAction is not null && !WaitingForTranslationLanguage;
    public IRelayCommand ReplaceCommand { get; }
    public IRelayCommand CopyCommand { get; }
    public IRelayCommand TransferResultCommand { get; }
    public IRelayCommand ProcessCommand { get; }
    public IRelayCommand InstructionsCommand { get; }
    public IRelayCommand NewCommand { get; }
    public IRelayCommand FreeCommand { get; }
    public IRelayCommand CancelCommand { get; }
    public IRelayCommand<ActionPreset> SelectPresetCommand { get; }
    public IRelayCommand<string> TranslateFromCommand { get; }

    /// <summary>Selects the action assigned to a quick preset.</summary>
    public void SelectPreset(ActionPreset? preset)
    {
        if (preset?.Action is null || !CanEditSession) return;
        SelectedAction = preset.Action;
        if (!WaitingForTranslationLanguage) processPreset();
    }

    /// <summary>Assigns an existing action to a quick preset and refreshes its caption.</summary>
    public void AssignPreset(int slot, ActionDefinition action)
    {
        ArgumentNullException.ThrowIfNull(action);
        ActionPreset? preset = Presets.FirstOrDefault(candidate => candidate.Slot == slot);
        if (preset is null) return;
        preset.Action = action;
        OnPropertyChanged(nameof(Presets));
        SelectPresetCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Replaces the selectable action set after a validated Actions-page save.</summary>
    public void ReloadActions(IReadOnlyList<ActionDefinition> actions, string? preferredActionId = null)
    {
        ArgumentNullException.ThrowIfNull(actions);
        string? previousId = preferredActionId ?? SelectedAction?.Id;
        Actions.Clear();
        foreach (ActionDefinition action in actions) Actions.Add(action);
        SelectedAction = Actions.FirstOrDefault(action => action.Id.Equals(previousId, StringComparison.OrdinalIgnoreCase)) ?? Actions.FirstOrDefault();
        foreach (ActionPreset preset in Presets) preset.Action = FindAction(preset.Action?.Id);
        OnPropertyChanged(nameof(Actions));
        SelectPresetCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Notifies action captions after the active UI locale changes.</summary>
    public void RefreshLocalizedActionLabels()
    {
        RefreshInputLanguages();
        UpdateDetectedLanguage();
        outputLanguages = CreateOutputLanguages();
        OnPropertyChanged(nameof(OutputLanguages));
        OnPropertyChanged(nameof(SelectedOutputLanguage));
        foreach (ActionPreset preset in Presets) preset.RefreshLabel();
        OnPropertyChanged(nameof(Actions));
    }

    /// <summary>Disables result actions and shows a safe-failure message.</summary>
    public void ShowFailure(string message)
    {
        ResetModelChoice();
        partialOutput = null;
        Session.State = InvocationState.Failed;
        Status = message;
        NotifyRequestChanged();
    }

    /// <summary>Publishes the completed local transformation to the preview.</summary>
    public void ShowResult(string output)
    {
        ResetModelChoice();
        partialOutput = null;
        Status = Session.SourceWindow == 0
            ? UiStrings.Get("ReviewResultCopyMessage")
            : UiStrings.Get("ReviewResultReplaceMessage");
        NotifyRequestChanged();
    }

    /// <summary>Clears the current result and prepares a safe manual-input session.</summary>
    public void ResetForNewInput()
    {
        ResetModelChoice();
        Session.ResetForNewInput();
        isChoosingAction = true;
        inputText = string.Empty;
        UpdateDetectedLanguage();
        selectedAction = Actions.FirstOrDefault();
        Session.ActionId = selectedAction?.Id;
        Status = UiStrings.Get("EnterTextProcessMessage");
        OnPropertyChanged(nameof(InputText));
        OnPropertyChanged(nameof(SelectedOutputLanguage));
        OnPropertyChanged(nameof(SelectedAction));
        NotifyRequestChanged();
    }

    /// <summary>Displays an isolated Free input in the session without retaining a replacement target.</summary>
    public void SetFreeInput(string input)
    {
        ResetModelChoice();
        Session.StartFreeInput(input);
        isChoosingAction = false;
        inputText = input;
        UpdateDetectedLanguage();
        OnPropertyChanged(nameof(InputText));
        OnPropertyChanged(nameof(SelectedOutputLanguage));
        NotifyRequestChanged();
    }

    /// <summary>Updates controls for a processing request started by the user.</summary>
    public void ShowTransforming(string message)
    {
        isChoosingAction = false;
        partialOutput = null;
        Status = message;
        NotifyRequestChanged();
    }

    /// <summary>Updates the incomplete preview without publishing a usable session result.</summary>
    public void ShowPartialResult(string output)
    {
        if (!IsTransforming) return;
        partialOutput = output;
        OnPropertyChanged(nameof(OutputText));
    }

    /// <summary>Updates the visible Full log warning when the Settings toggles change.</summary>
    public void SetFullLogActive(bool active) => IsFullLogActive = active;

    /// <summary>Updates the locale-cache warning after a cache or UI-language preference changes.</summary>
    public void SetUiTranslationRequired(bool required) => IsUiTranslationRequired = required;

    /// <summary>Shows the connection category that was actually selected for the current invocation.</summary>
    public void SetActiveConnection(ConnectionCategory category)
    {
        if (activeConnectionCategory == category) return;
        activeConnectionCategory = category;
        OnPropertyChanged(nameof(HasActiveConnection));
        OnPropertyChanged(nameof(ActiveConnectionCategory));
        OnPropertyChanged(nameof(ActiveConnectionSymbol));
        OnPropertyChanged(nameof(ActiveConnectionLabel));
        OnPropertyChanged(nameof(ActiveConnectionActivityLabel));
    }

    /// <summary>Records the actual provider and model independently of the transient selector.</summary>
    public void SetActiveConnection(ConnectionDefinition connection, ModelProfile profile)
    {
        activeProvider = connection.Provider;
        activeModel = profile.Model;
        SetActiveConnection(connection.Category);
        OnPropertyChanged(nameof(IsOpenAiAccountActive));
        OnPropertyChanged(nameof(ActiveConnectionSymbol));
        OnPropertyChanged(nameof(ActiveConnectionLabel));
    }

    private ActionDefinition? FindAction(string? actionId) => Actions.FirstOrDefault(action => action.Id.Equals(actionId, StringComparison.OrdinalIgnoreCase));

    private void UpdateDetectedLanguage()
    {
        DetectedLanguageName = GetDetectedLanguageName();
        OnPropertyChanged(nameof(AutomaticInputLabel));
        OnPropertyChanged(nameof(SelectedInputLanguage));
        NotifyLanguageChoicesChanged();
    }

    private string GetDetectedLanguageName()
    {
        if (Session.IsDetectingInputLanguage)
        {
            return UiStrings.Get("DetectingInputLanguageLabel");
        }
        if (Session.InputLanguageDetectionFailed)
        {
            return UiStrings.Get("InputLanguageDetectionFailedLabel");
        }
        string? languageCode = Session.DetectedInputLanguage;
        if (languageCode is null)
        {
            return Session.IsInputLanguageDetectionComplete ? UiStrings.Get("InputLanguageUndeterminedLabel") : string.Empty;
        }
        try
        {
            return CultureInfo.GetCultureInfo(languageCode).EnglishName;
        }
        catch (CultureNotFoundException)
        {
            return languageCode;
        }
    }

    private static IReadOnlyList<LanguageOption> CreateOutputLanguages()
    {
        string unchanged = UiStrings.Get("UnchangedOutputLanguageLabel");
        return [new LanguageOption("Unchanged", unchanged, unchanged, unchanged), .. LanguageCatalog.Supported];
    }
}

/// <summary>Describes a one-click translation using the current language preferences.</summary>
public sealed record TranslationDirection(LanguageOption Source, LanguageOption Destination)
{
    public string Label => $"{Source.EnglishName} → {Destination.EnglishName}";
}

/// <summary>Represents a transient choice, with null identifying neutral Default routing.</summary>
public sealed record SessionModelChoice(string? ProfileId, string Label);

/// <summary>Represents one user-configurable one-click action preset.</summary>
public sealed class ActionPreset(int slot, ActionDefinition? action) : ObservableObject
{
    private ActionDefinition? assignedAction = action;
    public int Slot { get; } = slot;
    public ActionDefinition? Action
    {
        get => assignedAction;
        set
        {
            if (!SetProperty(ref assignedAction, value)) return;
            OnPropertyChanged(nameof(Label));
        }
    }
    public string Label => Action?.DisplayName ?? UiStrings.Get("UnassignedActionLabel");

    /// <summary>Notifies the view that the action label was resolved again for a new locale.</summary>
    public void RefreshLabel() => OnPropertyChanged(nameof(Label));
}
