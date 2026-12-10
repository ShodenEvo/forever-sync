using System.Diagnostics;
using System.IO;
using System.Text.Json;
using ForeverSync;

internal static class ServiceSmoke
{
    // Run in a disposable Windows session with the service installed and signed in.
    public static async Task Run()
    {
        if (!ServiceSetup.Installed || GameWatchService.SelectedProfile != null)
            throw new InvalidOperationException("Use a test session with a fresh watcher service and no selected profile.");
        var root = Directory.CreateTempSubdirectory("forever-watcher-test-");
        try
        {
            string wtf = Directory.CreateDirectory(Path.Combine(root.FullName, "WTF")).FullName;
            var prefs = Preferences.Load(Path.Combine(root.FullName, "profile"));
            prefs.Username = "test";
            prefs.Wtf = wtf;
            prefs.StoreToken("service-observation-test");
            prefs.AfterGame = ExitUploadMode.Ask;
            prefs.Save();
            string journal = GameExitSync.Journal(prefs, wtf);
            using (var history = GameExitSync.Open(journal)) history.Record(1, "test-baseline");
            GameWatchService.SelectProfile(prefs.Folder, true);
            async Task Wait(Func<GameSession, bool> until)
            {
                for (int i = 0; i < 60; i++)
                {
                    if (until(JsonSerializer.Deserialize<GameSession>(File.ReadAllText(journal))!)) return;
                    await Task.Delay(500);
                }
                throw new TimeoutException("Service did not observe the synthetic WoW session.");
            }
            string game = Path.Combine(root.FullName, "Wow.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), game);
            using var child = Process.Start(new ProcessStartInfo(game, "/c ping -n 15 127.0.0.1 >nul")
                { UseShellExecute = false, CreateNoWindow = true })!;
            await Wait(s => s.Running);
            await child.WaitForExitAsync();
            await Wait(s => !s.Running && s.Pending);
            Console.WriteLine("PASS installed Windows service observed WoW launch and exit with the desktop closed and queued consent");
        }
        finally
        {
            GameWatchService.SelectProfile(Path.Combine(root.FullName, "profile"), false);
            root.Delete(true);
        }
    }
}
