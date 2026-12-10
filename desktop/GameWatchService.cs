using Microsoft.Win32;
using System.IO;
using System.ServiceProcess;

namespace ForeverSync;

internal sealed class GameWatchService : ServiceBase
{
    internal const string NameInScm = "ForeverSyncWatcher";
    const string ProfileKey = @"Software\EITS\ForeverSyncWatcher";
    readonly CancellationTokenSource stopping = new();
    Task? worker;

    internal GameWatchService()
    {
        ServiceName = NameInScm;
        AutoLog = false;
        CanShutdown = true;
    }

    internal static string? SelectedProfile =>
        Registry.CurrentUser.OpenSubKey(ProfileKey) is { } key ? ReadProfile(key) : null;

    static string? ReadProfile(RegistryKey key)
    {
        using (key) return key.GetValue("Profile") as string;
    }

    internal static void SelectProfile(string folder, bool enable)
    {
        using var key = Registry.CurrentUser.CreateSubKey(ProfileKey);
        if (enable) key.SetValue("Profile", folder);
        else if (string.Equals(key.GetValue("Profile") as string, folder, StringComparison.OrdinalIgnoreCase))
            key.DeleteValue("Profile", false);
    }

    protected override void OnStart(string[] args) => worker = Task.Run(() => Watch(stopping.Token));

    async Task Watch(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        try
        {
            do
            {
                try
                {
                    if (SelectedProfile is string profile && Directory.Exists(profile))
                        await GameExitSync.Poll(Preferences.Load(profile), null, token);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
                {
                    // A removable profile or game folder may become available again on the next poll.
                }
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    protected override void OnStop()
    {
        stopping.Cancel();
        worker?.Wait(TimeSpan.FromSeconds(15));
    }
    protected override void OnShutdown() => OnStop();
}
