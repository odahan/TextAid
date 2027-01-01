using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using TextAid.App;
using TextAid.Core;
using TextAid.Platform.Windows;
using TextAid.App.ViewModels;

namespace TextAid.App.Views;

/// <summary>Hosts one short-lived invocation and places it on the source monitor.</summary>
public partial class MainWindow : Window
{
    private readonly Action showApplicationMenu;
    private readonly InvocationSession session;
    private ICommand? pendingResultCommand;
    private Key pendingResultKey;
    private readonly DispatcherTimer captureIndicatorTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    public MainWindow(InvocationSession session, Action showApplicationMenu, Action<MainWindow, InvocationSession> replace, Action<MainWindow, InvocationSession> copy, Action<MainWindow, InvocationSession> process, Action<MainWindow, InvocationSession> instructions, Action<MainWindow, InvocationSession> reset, Action<MainWindow, InvocationSession> free, bool isUiTranslationRequired)
    {
        InitializeComponent();
        VersionText.Text = $"v{App.DisplayVersion}";
        this.session = session;
        this.showApplicationMenu = showApplicationMenu ?? throw new ArgumentNullException(nameof(showApplicationMenu));
        var viewModel = new MainViewModel(session, () => replace(this, session), () => copy(this, session), () => process(this, session), () => instructions(this, session), () => reset(this, session), () => free(this, session), Close, isUiTranslationRequired);
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        DataContext = viewModel;
        captureIndicatorTimer.Tick += (_, _) =>
        {
            captureIndicatorTimer.Stop();
            CaptureIndicator.Visibility = Visibility.Visible;
        };
        captureIndicatorTimer.Start();

        SourceInitialized += (_, _) =>
        {
            nint handle = new WindowInteropHelper(this).Handle;
            WindowsShell.CenterWindowOnSource(handle, session.SourceWindow, Width, Height);
            WindowsShell.TryEnableDarkCaption(handle);
        };
        Loaded += (_, _) =>
        {
            WindowsShell.CenterWindowOnSource(new WindowInteropHelper(this).Handle, session.SourceWindow, Width, Height);
            ActivateForUserInput();
        };
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewKeyUp += OnPreviewKeyUp;
        Deactivated += (_, _) => pendingResultCommand = null;
        Closed += (_, _) =>
        {
            captureIndicatorTimer.Stop();
            viewModel.ResetModelChoice();
            if (session.State is not InvocationState.Replaced and not InvocationState.Copied) session.State = InvocationState.Cancelled;
            session.Cancellation.Cancel();
            session.Dispose();
        };
    }

    /// <summary>Finishes initialization in the already visible session window.</summary>
    public void CompleteCapture(string input, IReadOnlyList<ActionDefinition> actions, IReadOnlyList<string> presetActionIds,
        string? preferredActionId, string status, bool failed)
    {
        captureIndicatorTimer.Stop();
        CaptureIndicator.Visibility = Visibility.Hidden;
        ((MainViewModel)DataContext).CompleteCapture(input, actions, presetActionIds, preferredActionId, status, failed);
        if (IsActive) Keyboard.Focus(InputEditor);
    }

    /// <summary>Captures result shortcuts before text editors handle them, preserving ordinary Ctrl+C.</summary>
    private void OnPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape)
        {
            if (SourceLanguagePicker.IsDropDownOpen) return;
            pendingResultCommand = null;
            Close();
            return;
        }

        MainViewModel viewModel = (MainViewModel)DataContext;
        ICommand? command = (args.Key, Keyboard.Modifiers) switch
        {
            (Key.C, ModifierKeys.Control | ModifierKeys.Shift) => viewModel.CopyCommand,
            (Key.Enter, ModifierKeys.Control) => viewModel.ReplaceCommand,
            _ => null
        };
        if (command is null) return;

        args.Handled = true;
        if (args.IsRepeat) return;
        pendingResultCommand = command.CanExecute(null) ? command : null;
        pendingResultKey = args.Key;
    }

    /// <summary>Runs a result action once all shortcut keys are released, before returning focus to the source.</summary>
    private void OnPreviewKeyUp(object sender, KeyEventArgs args)
    {
        if (pendingResultCommand is null) return;
        if (args.Key == pendingResultKey) args.Handled = true;
        if (Keyboard.IsKeyDown(pendingResultKey) || Keyboard.Modifiers != ModifierKeys.None) return;

        ICommand command = pendingResultCommand;
        pendingResultCommand = null;
        if (command.CanExecute(null)) command.Execute(null);
    }

    /// <summary>Shows a safe operation failure and leaves only cancellation available.</summary>
    public void ShowFailure(string message) => ((MainViewModel)DataContext).ShowFailure(message);

    /// <summary>Shows the completed transformation and enables the safe result actions.</summary>
    public void ShowResult(string output)
    {
        ((MainViewModel)DataContext).ShowResult(output);
        ShowRenderedMarkdownIfAvailable();
    }

    /// <summary>Refreshes the view when processing starts from the editable input.</summary>
    public void ShowTransforming(string message) => ((MainViewModel)DataContext).ShowTransforming(message);

    /// <summary>Shows incomplete output as plain text while result actions remain disabled.</summary>
    public void ShowPartialResult(string output)
    {
        MarkdownPreview.Visibility = Visibility.Collapsed;
        PlainTextPreview.Visibility = Visibility.Visible;
        ((MainViewModel)DataContext).ShowPartialResult(output);
    }

    /// <summary>Clears this transaction for a safe new manual input.</summary>
    public void ResetForNewInput()
    {
        MarkdownPreview.Document = null;
        MarkdownPreview.Visibility = Visibility.Collapsed;
        PlainTextPreview.Visibility = Visibility.Visible;
        ((MainViewModel)DataContext).ResetForNewInput();
    }

    /// <summary>Updates the persistent Full log indicator without closing the active session.</summary>
    public void SetFullLogActive(bool active) => ((MainViewModel)DataContext).SetFullLogActive(active);

    /// <summary>Updates the destination or presents a language choice in the preview.</summary>
    public bool TryResolveTranslationDestination(string? inputLanguage) =>
        ((MainViewModel)DataContext).TryResolveTranslationDestination(inputLanguage);

    /// <summary>Updates the persistent UI-translation warning without closing the active session.</summary>
    public void SetUiTranslationRequired(bool required) => ((MainViewModel)DataContext).SetUiTranslationRequired(required);

    /// <summary>Shows the deployment category of the provider selected for this invocation.</summary>
    public void SetActiveConnection(ConnectionCategory category) => ((MainViewModel)DataContext).SetActiveConnection(category);

    /// <summary>Shows the exact provider/model that is running.</summary>
    public void SetActiveConnection(ConnectionDefinition connection, ModelProfile profile) => ((MainViewModel)DataContext).SetActiveConnection(connection, profile);

    /// <summary>Reloads selector choices after a valid configuration change.</summary>
    public void RefreshModelChoices(ConfigurationSnapshot configuration, IReadOnlyList<ModelProfile> profiles) =>
        ((MainViewModel)DataContext).RefreshModelChoices(configuration, profiles);

    /// <summary>Reloads selector choices from the saved configuration.</summary>
    public void RefreshModelChoices()
    {
        ConfigurationSnapshot configuration = UserConfiguration.LoadConfiguration();
        RefreshModelChoices(configuration, new ProfileResolver(configuration, new DpapiSecretVault()).GetSelectableProfiles());
    }

    /// <summary>Clears an unused one-action selection.</summary>
    public void ResetModelChoice() => ((MainViewModel)DataContext).ResetModelChoice();

    /// <summary>Refreshes the action selector after a validated editor save.</summary>
    public void ReloadActions(IReadOnlyList<ActionDefinition> actions) => ((MainViewModel)DataContext).ReloadActions(actions);

    /// <summary>Replaces the captured selection with isolated Free input.</summary>
    public void SetFreeInput(string input) => ((MainViewModel)DataContext).SetFreeInput(input);

    /// <summary>Refreshes action captions after the active UI locale changes.</summary>
    public void RefreshLocalizedActionLabels() => ((MainViewModel)DataContext).RefreshLocalizedActionLabels();

    /// <summary>Activates this invocation window before placing keyboard input in its editor.</summary>
    public void ActivateForUserInput()
    {
        Activate();
        WindowsShell.TryActivateWindow(new WindowInteropHelper(this).Handle);
        Activate();
        InputEditor.Focus();
        Keyboard.Focus(InputEditor);
    }

    private void OnEditPreset(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || !int.TryParse(button.Tag?.ToString(), out int slot)) return;
        var menu = new ContextMenu { Style = (Style)FindResource("TrayContextMenuStyle") };
        MainViewModel viewModel = (MainViewModel)DataContext;
        foreach (ActionDefinition action in viewModel.Actions)
        {
            var item = new MenuItem { Header = action.DisplayName, Style = (Style)FindResource("TrayMenuItemStyle") };
            item.Click += (_, _) =>
            {
                UserConfiguration.SaveActionPreset(slot, action.Id);
                viewModel.AssignPreset(slot, action);
            };
            menu.Items.Add(item);
        }

        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        button.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void OnShowApplicationMenu(object sender, RoutedEventArgs e) => showApplicationMenu();

    /// <summary>Opens the same source list from the preview for less frequent languages.</summary>
    private void OnChooseOtherLanguage(object sender, RoutedEventArgs e)
    {
        SourceLanguagePicker.Focus();
        SourceLanguagePicker.IsDropDownOpen = true;
    }

    private void OnShowRawMarkdown(object sender, RoutedEventArgs e)
    {
        MarkdownPreview.Visibility = Visibility.Collapsed;
        PlainTextPreview.Visibility = Visibility.Visible;
    }

    private void OnShowRenderedMarkdown(object sender, RoutedEventArgs e) => ShowRenderedMarkdownIfAvailable();

    private void ShowRenderedMarkdownIfAvailable()
    {
        FlowDocument? document = null;
        bool rendered = session.MarkdownOutputEnabled
            && session.HasCurrentResult
            && MarkdownPreviewRenderer.TryCreateDocument(session.OutputText!, out document);

        MarkdownPreview.Document = rendered ? document : null;
        MarkdownPreview.Visibility = rendered ? Visibility.Visible : Visibility.Collapsed;
        PlainTextPreview.Visibility = rendered ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.OutputText) && !session.HasCurrentResult)
        {
            MarkdownPreview.Document = null;
            MarkdownPreview.Visibility = Visibility.Collapsed;
            PlainTextPreview.Visibility = Visibility.Visible;
        }
        if (e.PropertyName == nameof(MainViewModel.MarkdownOutputEnabled)
            && sender is MainViewModel { MarkdownOutputEnabled: false })
        {
            OnShowRawMarkdown(this, new RoutedEventArgs());
        }
    }
}
