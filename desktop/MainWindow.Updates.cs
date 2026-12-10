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
    bool requestedInstall;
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
        if ((!requestedInstall && prefs.Updates != UpdateBehavior.InstallWhenIdle) || available == null) return;
        _ = Dispatcher.InvokeAsync(async () =>
        {
            if ((requestedInstall || prefs.Updates == UpdateBehavior.InstallWhenIdle) && available is { } update &&
                !busy && !checking && !exitRequested && IsEnabled && !updateLifetime.IsCancellationRequested)
            {
                requestedInstall = false;
                await ApplyUpdate(update);
            }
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
            requestedInstall = manual && available != null;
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
        await Run("Preparing the application update…", async () =>
        {
            available = null;
            string exe = Environment.ProcessPath!;
            string? staged = null;
            try
            {
                staged = Path.Combine(Path.GetDirectoryName(exe)!, $".ForeverSync-{Guid.NewGuid():N}.tmp");
                BusyBar.IsIndeterminate = false;
                var progress = new Progress<int>(percent =>
                {
                    if (busy) BusyBar.Value = percent;
                });
                await Task.Run(() => ReleaseUpdates.Download(update, exe, staged, progress, updateLifetime.Token));
                ReleaseUpdates.ReplaceExecutable(staged, exe, update.Version);
                restartPath = exe;
                UpdateStatus.Text = $"Version {update.Version} is ready to restart.";
                Say("");
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or Win32Exception or IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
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
