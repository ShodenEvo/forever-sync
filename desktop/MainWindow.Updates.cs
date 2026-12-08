using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;

namespace ForeverSync;

public partial class MainWindow
{
    readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromDays(1) };
    readonly CancellationTokenSource updateLifetime = new();
    AppUpdate? available;
    bool checking;
    string? restartPath;

    void RefreshUpdateButton()
    {
        UpdateButton.Content = restartPath != null ? "Restart Forever Sync" :
            available != null ? $"Update to {available.Version}" : "Check for updates";
        UpdateButton.IsEnabled = !busy && !checking;
    }

    void ChangeUpdatePreference()
    {
        if (!Enum.TryParse<UpdateBehavior>(UpdatePicker.SelectedValue as string, out var choice) || choice == prefs.Updates) return;
        var previous = prefs.Updates;
        prefs.Updates = choice;
        try { prefs.Save(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            prefs.Updates = previous;
            UpdatePicker.SelectedValue = previous.ToString();
            UpdateStatus.Text = "Could not save your update preference.";
            return;
        }
        if (available == null) StartAutomaticCheck();
        else QueueAutomaticInstall();
    }

    void StartAutomaticCheck()
    {
        if (prefs.Updates != UpdateBehavior.Manual && !busy && !checking && restartPath == null)
            _ = CheckForUpdate(false);
    }

    void QueueAutomaticInstall()
    {
        if (prefs.Updates != UpdateBehavior.InstallWhenIdle || available == null) return;
        _ = Dispatcher.InvokeAsync(async () =>
        {
            if (prefs.Updates == UpdateBehavior.InstallWhenIdle && available is { } update &&
                !busy && !checking && !exitRequested && IsEnabled && !updateLifetime.IsCancellationRequested)
                await ApplyUpdate(update);
        }, DispatcherPriority.Background);
    }

    async Task CheckForUpdate(bool manual)
    {
        checking = true;
        RefreshUpdateButton();
        if (manual) UpdateStatus.Text = "Checking GitHub…";
        try
        {
            available = await ReleaseUpdates.Check(updateLifetime.Token);
            UpdateStatus.Text = available != null ? $"Version {available.Version} is available." :
                manual ? "No newer stable release." : "";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (manual) UpdateStatus.Text = ex is InvalidDataException ? ex.Message : "Could not check GitHub. Try again later.";
        }
        finally { checking = false; RefreshUpdateButton(); QueueAutomaticInstall(); }
    }

    async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (busy || checking) return;
        if (restartPath != null)
        {
            try
            {
                Process.Start(new ProcessStartInfo(restartPath) { UseShellExecute = true });
                exitRequested = true;
                Close();
            }
            catch (Win32Exception) { UpdateStatus.Text = "Windows could not start the update. Reopen Forever Sync to try again."; }
            return;
        }
        if (available is not { } update) { await CheckForUpdate(true); return; }

        bool installer = update.Asset == ReleaseUpdates.Installer;
        string action = installer ? "Forever Sync will close and Windows Installer will open." :
            "You can restart Forever Sync when the download finishes.";
        if (MessageBox.Show(this, $"Download Forever Sync {update.Version} from GitHub?\n\n{action}",
            "Update Forever Sync", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        await ApplyUpdate(update);
    }

    async Task ApplyUpdate(AppUpdate update)
    {
        if (!ReleaseUpdates.IsPackaged)
        {
            available = null;
            RefreshUpdateButton();
            UpdateStatus.Text = "Use a packaged Windows edition to install updates.";
            return;
        }
        bool installer = update.Asset == ReleaseUpdates.Installer;
        await Run("Downloading the application update…", async () =>
        {
            string exe = Environment.ProcessPath!;
            string? staged = null;
            try
            {
                string folder = installer ? Directory.CreateTempSubdirectory("ForeverSync-update-").FullName : Path.GetDirectoryName(exe)!;
                staged = Path.Combine(folder, installer ? update.Asset : $".ForeverSync-{Guid.NewGuid():N}.tmp");
                BusyBar.IsIndeterminate = false;
                var progress = new Progress<int>(percent =>
                {
                    if (available == update && busy) BusyBar.Value = percent;
                });
                await ReleaseUpdates.Download(update, staged, progress, updateLifetime.Token);
                if (installer)
                {
                    Process.Start(new ProcessStartInfo(staged) { UseShellExecute = true });
                    staged = null; // Windows Installer still needs the downloaded package.
                    exitRequested = true;
                }
                else
                {
                    ReleaseUpdates.ReplaceExecutable(staged, exe, update.Version);
                    restartPath = exe;
                    UpdateStatus.Text = $"Version {update.Version} is ready to restart.";
                }
                available = null;
                Say("");
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or Win32Exception or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                available = null;
                UpdateStatus.Text = "Update interrupted. Check again to retry.";
                Say(ex.Message, true);
            }
            finally
            {
                if (staged != null && File.Exists(staged)) File.Delete(staged);
            }
        });
    }
}
