using System.Windows;
using System.Windows.Threading;
using System.Diagnostics;

namespace ForeverSync;

public partial class MainWindow
{
    readonly DispatcherTimer gameTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    readonly CancellationTokenSource gameLifetime = new();
    bool checkingGame;
    string? shownMessage;

    void InitializeGameWatcher()
    {
        ExitUploadPicker.SelectedValue = prefs.AfterGame.ToString();
        ExitUploadPicker.SelectionChanged += (_, _) =>
        {
            if (!Enum.TryParse<ExitUploadMode>(ExitUploadPicker.SelectedValue as string, out var mode) || mode == prefs.AfterGame) return;
            var previous = prefs.AfterGame;
            prefs.AfterGame = mode;
            try { prefs.Save(); }
            catch (Exception e)
            {
                prefs.AfterGame = previous;
                ExitUploadPicker.SelectedValue = previous.ToString();
                Say(e.Message, true);
            }
        };
        ServiceProfile.IsChecked = string.Equals(GameWatchService.SelectedProfile, prefs.Folder, StringComparison.OrdinalIgnoreCase);
        ShowServiceSetup();
        gameTimer.Tick += async (_, _) => await CheckGame();
    }

    void ShowServiceSetup()
    {
        bool installed = ServiceSetup.Installed;
        UpdateService.Visibility = installed && ServiceSetup.UpdateAvailable ? Visibility.Visible : Visibility.Collapsed;
        ManageService.Content = installed ? "Remove Windows service…" : "Install Windows service…";
        ServiceInfo.Text = installed ? "Windows starts the service at sign-in. Ask mode waits for the desktop app."
            : "The service can upload while the desktop app is closed.";
    }

    async void ManageService_Click(object sender, RoutedEventArgs e)
    {
        bool upgrade = sender == UpdateService;
        bool install = upgrade || !ServiceSetup.Installed;
        if (!ReleaseUpdates.IsPackaged) { Say("Use a packaged Windows edition for service setup.", true); return; }
        if (!Confirm("Windows service", upgrade ? "Update the installed watcher with this desktop version? Windows will request administrator approval."
            : install ? "Install the per-user watcher on this PC and enable this profile? Windows will request administrator approval."
            : "Remove the watcher from this PC for all Windows users?")) return;
        await Run("Configuring the Windows service…", async () =>
        {
            using var setup = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, install ? "--install-service" : "--remove-service")
                { UseShellExecute = true, Verb = "runas" })!;
            await setup.WaitForExitAsync();
            ShowServiceSetup();
            if (setup.ExitCode != 0) throw new InvalidOperationException("Service setup did not finish.");
            if (upgrade) { Say("Service updated. Sign out of Windows and back in to run the new version."); return; }
            GameWatchService.SelectProfile(prefs.Folder, install);
            ServiceProfile.IsChecked = install;
            Say(install ? "Service installed. Sign out of Windows and back in to start it." : "Service removed. Sign out of Windows to end the current instance.");
        });
    }

    void ServiceProfile_Click(object sender, RoutedEventArgs e)
    {
        try { GameWatchService.SelectProfile(prefs.Folder, ServiceProfile.IsChecked == true); }
        catch (Exception ex)
        {
            ServiceProfile.IsChecked = !ServiceProfile.IsChecked;
            Say(ex.Message, true);
        }
    }

    internal async Task CheckGame(Func<bool>? confirmUpload = null)
    {
        if (checkingGame || client == null || exitRequested) return;
        checkingGame = true;
        var activeClient = client;
        bool confirmed = false;
        try
        {
            var saved = Preferences.Load(prefs.Folder, prefs.ServiceAddress);
            var message = await Task.Run(() => GameExitSync.Poll(saved, () => Dispatcher.InvokeAsync<bool?>(() =>
            {
                bool CanUpload() => !busy && !exitRequested && !gameLifetime.IsCancellationRequested && IsEnabled &&
                    activeClient == client && prefs.AfterGame == ExitUploadMode.Ask && prefs.Wtf == saved.Wtf;
                if (!CanUpload()) return null;
                if (!IsVisible) RestoreFromTray();
                bool accepted = confirmUpload?.Invoke() ?? Confirm("Upload changed settings?",
                    "WoW closed and the WTF folder changed on this PC. Upload settings for all accounts now?");
                if (!accepted) return false;
                if (!CanUpload()) return null;
                confirmed = true;
                BeginWork("Uploading the WTF folder after WoW closed…");
                return true;
            }).Task, gameLifetime.Token, uploadProgress: saved.AfterGame == ExitUploadMode.Ask ? UploadProgress() : null));
            if (activeClient != client || saved.Wtf != prefs.Wtf || gameLifetime.IsCancellationRequested || message == null) return;
            WatcherInfo.Text = message;
            if (confirmed)
            {
                shownMessage = message;
                try { await Refresh(); }
                catch (Exception ex)
                {
                    Say($"{message} Could not refresh cloud details. {ex.Message}", true);
                    return;
                }
                Say(message);
            }
            else if (shownMessage != message && message.Length > 0 && !busy)
            {
                shownMessage = message;
                await Run("Refreshing account revisions…", async () => { await Refresh(); Say(message); });
            }
            else if (message.Length == 0) shownMessage = null;
        }
        catch (OperationCanceledException) when (gameLifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            WatcherInfo.Text = ex.Message;
            if (confirmed) Say(ex.Message, true);
        }
        finally
        {
            if (confirmed) EndWork();
            checkingGame = false;
        }
    }
}
