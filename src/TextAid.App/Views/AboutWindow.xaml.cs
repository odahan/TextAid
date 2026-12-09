using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Navigation;
using TextAid.Platform.Windows;

namespace TextAid.App.Views;

/// <summary>Shows product identity and the version embedded in the application assembly.</summary>
public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        DataContext = new { VersionText = $"Version {App.DisplayVersion}" };
        Loaded += (_, _) => ActivateForUserInput();
        SourceInitialized += (_, _) => WindowsShell.TryEnableDarkCaption(new WindowInteropHelper(this).Handle);
    }

    /// <summary>Activates the About window after an explicit tray-menu request.</summary>
    public void ActivateForUserInput()
    {
        Activate();
        WindowsShell.TryActivateWindow(new WindowInteropHelper(this).Handle);
        Activate();
        Focus();
    }

    private void OnNavigate(object sender, RequestNavigateEventArgs args)
    {
        Process.Start(new ProcessStartInfo(args.Uri.AbsoluteUri) { UseShellExecute = true });
        args.Handled = true;
    }
}
