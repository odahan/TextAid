using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OD.GitHubUpdater;

namespace TextAid.App.ViewModels;

/// <summary>Checks for a release and prepares installation after the user agrees.</summary>
internal sealed partial class UpdateViewModel(Func<object, object> findResource, Func<bool> canClose)
    : ObservableObject
{
    private readonly GitHubUpdater updater = new(new UpdateOptions
    {
        Owner = "odahan",
        Repository = "TextAid",
        AssetName = "TextAid.exe"
    });

    [ObservableProperty] private string status = string.Empty;
    [ObservableProperty] private string? details;
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private bool canInstall;
    [ObservableProperty] private bool showDownloadProgress;
    [ObservableProperty] private double downloadPercent;
    private UpdateInfo? candidate;

    /// <summary>Displays an error from the separate update process.</summary>
    internal UpdateViewModel(Func<object, object> findResource, UpdateDiagnostic failure)
        : this(findResource, () => false)
    {
        Status = Label("UpdateFailedMessage");
        Details = failure.Message;
    }

    /// <summary>Signals that the updater has started the process that will replace the executable.</summary>
    internal event Action? ReadyToExit;

    [RelayCommand]
    private async Task CheckAsync(CancellationToken cancellationToken)
    {
        if (IsBusy) return;
        IsBusy = true;
        CanInstall = false;
        Details = null;
        Status = Label("UpdateCheckingMessage");
        try
        {
            CheckResult result = await updater.CheckAsync(force: true, cancellationToken: cancellationToken);
            candidate = result.Update;
            CanInstall = candidate is not null;
            Status = candidate is { } update
                ? string.Format(CultureInfo.CurrentCulture, Label("UpdateAvailableMessage"), update.RemoteVersion)
                : Label(result.Status == CheckStatus.Failed ? "UpdateCheckFailedMessage" : "UpdateCurrentMessage");
            Details = result.Diagnostic?.Message;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Status = Label("UpdateCancelledMessage");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task InstallAsync(CancellationToken cancellationToken)
    {
        if (IsBusy || candidate is not { } update) return;
        IsBusy = true;
        CanInstall = false;
        Details = null;
        DownloadPercent = 0;
        ShowDownloadProgress = true;
        Status = Label("UpdateDownloadingMessage");
        var progress = new Progress<long>(received => DownloadPercent = Math.Clamp(100d * received / update.AssetSize, 0d, 100d));
        try
        {
            InstallResult result = await updater.InstallAsync(update, canClose, progress, cancellationToken);
            if (result.Status == InstallStatus.ReadyToExit)
            {
                ReadyToExit?.Invoke();
                return;
            }

            Status = Label(result.Status == InstallStatus.Cancelled ? "UpdateCancelledMessage" : "UpdateFailedMessage");
            Details = result.Diagnostic?.Message;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Status = Label("UpdateCancelledMessage");
        }
        finally
        {
            ShowDownloadProgress = false;
            IsBusy = false;
            CanInstall = true;
        }
    }

    /// <summary>Requests cancellation of the current check or download.</summary>
    internal void Cancel()
    {
        CheckCommand.Cancel();
        InstallCommand.Cancel();
    }

    private string Label(string key) => (string)findResource(key);
}
