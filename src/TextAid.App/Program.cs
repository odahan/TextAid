using OD.GitHubUpdater;
using TextAid.App.ViewModels;
using TextAid.App.Views;

namespace TextAid.App;

/// <summary>Handles the updater process before starting the normal tray application.</summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (GitHubUpdater.TryHandleUpdateMode(args, null))
        {
            UpdateDiagnostic? failure = GitHubUpdater.ApplyUpdateModeAsync(showFailureMessage: false)
                .GetAwaiter().GetResult();
            if (failure is null) return 0;

            var updateApp = new App();
            updateApp.InitializeComponent();
            new UpdateWindow(new UpdateViewModel(updateApp.FindResource, failure)).ShowDialog();
            return 1;
        }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
