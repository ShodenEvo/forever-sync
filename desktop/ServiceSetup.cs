using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using Microsoft.Win32;

namespace ForeverSync;

internal static class ServiceSetup
{
    const string Key = @"SYSTEM\CurrentControlSet\Services\" + GameWatchService.NameInScm;
    internal static bool Installed { get { using var key = Registry.LocalMachine.OpenSubKey(Key); return key != null; } }
    internal static string WorkerPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EITS Forever Sync Watcher", "ForeverSync.exe");
    internal static bool UpdateAvailable => File.Exists(WorkerPath) &&
        Version.TryParse(FileVersionInfo.GetVersionInfo(WorkerPath).FileVersion, out var version) &&
        Version.Parse(version.ToString(3)) < ReleaseUpdates.Current;

    static void Sc(params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe")) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new IOException(output);
    }

    internal static void Configure(bool install)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) || !ReleaseUpdates.IsPackaged)
            throw new InvalidOperationException("Run service setup from a packaged Forever Sync client with administrator approval.");
        string exe = WorkerPath;
        string directory = Path.GetDirectoryName(exe)!;
        string command = $"\"{exe}\" --service";
        GameFolders.EnsurePlainPath(exe);
        using var key = Registry.LocalMachine.OpenSubKey(Key);
        if (key != null && (!string.Equals(key.GetValue("ImagePath") as string, command, StringComparison.OrdinalIgnoreCase) ||
            !Equals(key.GetValue("Type"), 0x50))) throw new IOException("Another service uses the Forever Sync watcher name.");
        if (!install)
        {
            foreach (var service in System.ServiceProcess.ServiceController.GetServices())
            {
                using (service)
                {
                    if (!service.ServiceName.StartsWith(GameWatchService.NameInScm + "_", StringComparison.OrdinalIgnoreCase) ||
                        service.Status == System.ServiceProcess.ServiceControllerStatus.Stopped) continue;
                    service.Stop();
                    service.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                }
            }
            if (key != null) Sc("delete", GameWatchService.NameInScm);
            if (File.Exists(exe)) File.Delete(exe);
            return;
        }
        Directory.CreateDirectory(directory);
        string staging = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.Copy(Environment.ProcessPath!, staging);
            if (File.Exists(exe)) File.Replace(staging, exe, null);
            else File.Move(staging, exe);
            if (key == null) Sc("create", GameWatchService.NameInScm, "type=", "userown", "start=", "auto",
                "binPath=", command, "DisplayName=", "Forever Sync game watcher");
        }
        finally { File.Delete(staging); }
    }
}
