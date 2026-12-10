using System.IO;
using System.Security.Cryptography;
using ForeverSync;

internal static class UpdateSmoke
{
    public static async Task Run()
    {
        await IncrementalUpdateSmoke.Run();
        byte[] data = RandomNumberGenerator.GetBytes(200000);
        string digest = "sha256:" + Convert.ToHexString(SHA256.HashData(data));
        var exe = new ReleaseUpdates.AssetInfo(ReleaseUpdates.Executable, digest, data.Length, "uploaded");
        var msi = exe with { Name = ReleaseUpdates.Installer };
        var release = new ReleaseUpdates.ReleaseInfo("v1.10.0", false, false, [exe, msi]);
        var older = new Version(1, 9, 0);
        var next = ReleaseUpdates.Select(release, exe.Name, older)!;
        if (next.Version != new Version(1, 10, 0) || next.Asset != exe.Name ||
            ReleaseUpdates.Select(release, msi.Name, older)?.Asset != msi.Name ||
            ReleaseUpdates.Select(release, exe.Name, next.Version) != null ||
            ReleaseUpdates.Select(release, exe.Name, new Version(2, 0, 0)) != null ||
            ReleaseUpdates.Select(release with { Prerelease = true }, exe.Name, older) != null ||
            ReleaseUpdates.Select(release with { Draft = true }, exe.Name, older) != null)
            throw new Exception("Release selection failed.");
        try
        {
            ReleaseUpdates.Select(release with { Assets = [exe with { Digest = null }] }, exe.Name, older);
            throw new Exception("Accepted a missing release digest.");
        }
        catch (InvalidDataException) { }
        var progress = new Progress<int>();
        using var output = new MemoryStream();
        await ReleaseUpdates.VerifyAndCopy(new MemoryStream(data), output, next, progress, default);
        if (!data.SequenceEqual(output.ToArray())) throw new Exception("Download changed in transit.");
        foreach (byte[] damaged in new[] { data[..^1], data.Append((byte)0).ToArray(), new byte[data.Length] })
        {
            try
            {
                await ReleaseUpdates.VerifyAndCopy(new MemoryStream(damaged), Stream.Null, next, progress, default);
                throw new Exception("Accepted a damaged download.");
            }
            catch (InvalidDataException) { }
        }
        Console.WriteLine("PASS edition selection, numeric versions, stable releases, required digest, download integrity and byte counts");
        var folder = Directory.CreateTempSubdirectory("forever-sync-replacement-");
        try
        {
            var target = Path.Combine(folder.FullName, "ForeverSync.exe");
            var staged = Path.Combine(folder.FullName, "download.tmp");
            File.WriteAllText(target, "previous copy");
            File.Copy(typeof(App).Assembly.Location, staged);
            ReleaseUpdates.ReplaceExecutable(staged, target, ReleaseUpdates.Current);
            if (File.Exists(staged) || File.ReadAllText(target + ".previous") != "previous copy")
                throw new Exception("Replacement or backup failed.");
            Console.WriteLine("PASS in-place replacement and previous-version backup");
        }
        finally { folder.Delete(true); }
        await TestSidebar();
    }

    static Task TestSidebar()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var app = new App();
            app.InitializeComponent();
            var profile = Directory.CreateTempSubdirectory("forever-sync-update-test-");
            var prefs = Preferences.Load(profile.FullName);
            prefs.Updates = UpdateBehavior.Manual;
            prefs.WhenClosed = CloseBehavior.Exit;
            var window = new MainWindow(prefs);
            window.ContentRendered += async (_, _) =>
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                    while (!window.UpdateButton.IsEnabled) await Task.Delay(50, timeout.Token);
                    if (window.VersionLabel.Text != $"Version {ReleaseUpdates.Current}" ||
                        window.UpdatePicker.SelectedValue as string != "Manual") throw new Exception("Update sidebar defaults failed.");
                    window.UpdateButton.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    while (!window.UpdateButton.IsEnabled) await Task.Delay(50, timeout.Token);
                    if (string.IsNullOrWhiteSpace(window.UpdateStatus.Text)) throw new Exception("Manual check returned no feedback.");
                    Console.WriteLine("PASS sidebar version and manual check: " + window.UpdateStatus.Text);
                    window.UpdatePicker.SelectedValue = "Notify";
                    if (Preferences.Load(profile.FullName).Updates != UpdateBehavior.Notify) throw new Exception("Update preference was lost.");
                    Console.WriteLine("PASS persisted update preference");
                    done.SetResult();
                }
                catch (Exception ex) { done.SetException(ex); }
                finally { window.Close(); }
            };
            app.Run(window);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }
}
