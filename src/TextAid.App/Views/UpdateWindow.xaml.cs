using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using TextAid.App.ViewModels;
using TextAid.Platform.Windows;

namespace TextAid.App.Views;

/// <summary>Displays update consent, download progress, and errors with TextAid's window styles.</summary>
public partial class UpdateWindow : Window
{
    private readonly UpdateViewModel viewModel;
    private bool readyToExit;

    internal UpdateWindow(UpdateViewModel viewModel, bool checkOnOpen = false)
    {
        InitializeComponent();
        this.viewModel = viewModel;
        DataContext = viewModel;
        SourceInitialized += (_, _) => WindowsShell.TryEnableDarkCaption(new WindowInteropHelper(this).Handle);
        viewModel.ReadyToExit += () =>
        {
            readyToExit = true;
            DialogResult = true;
        };
        if (checkOnOpen)
            Loaded += (_, _) => viewModel.CheckCommand.Execute(null);
    }

    /// <inheritdoc />
    protected override void OnClosing(CancelEventArgs e)
    {
        if (viewModel.IsBusy && !readyToExit)
        {
            viewModel.Cancel();
            e.Cancel = true;
        }
        base.OnClosing(e);
    }

    private void OnDismiss(object sender, RoutedEventArgs e) => Close();
}
