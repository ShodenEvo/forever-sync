using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace ForeverSync;

public partial class MainWindow : Window
{
    readonly Preferences prefs;
    Dictionary<string, Snapshot> cloud = new(StringComparer.OrdinalIgnoreCase);
    SyncClient? client;
    string? wtf;
    bool register, busy, haveCloudList, passwordWasFilled;
    Forms.NotifyIcon? tray;
    bool exitRequested, notified;

    public MainWindow() : this(Preferences.Load()) { }

    internal MainWindow(Preferences preferences)
    {
        prefs = preferences;
        InitializeComponent();
        InitializeGameWatcher();
        VersionLabel.Text = $"Version {ReleaseUpdates.Current}";
        UpdatePicker.SelectedValue = prefs.Updates.ToString();
        UpdatePicker.SelectionChanged += (_, _) => ChangeUpdatePreference();
        updateTimer.Tick += (_, _) => StartAutomaticCheck();
        ClosePicker.SelectedValue = prefs.WhenClosed.ToString();
        ClosePicker.SelectionChanged += (_, _) =>
        {
            if (Enum.TryParse<CloseBehavior>(ClosePicker.SelectedValue as string, out var choice))
                SaveCloseBehavior(choice);
        };
        MachineLabel.Text = Environment.MachineName;
        Username.Text = prefs.Username;
        Username.TextChanged += (_, _) =>
        {
            if (passwordWasFilled || (!register && IsSavedUser && prefs.SavedPassword != null)) FillSavedPassword();
        };
    }

    async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= Window_Loaded;
        gameTimer.Start();
        updateTimer.Start();
        StartAutomaticCheck();
        await Run("Looking for WoW Forever…", async () =>
        {
            wtf = await Task.Run(() => GameFolders.Detect(prefs.Wtf));
            if (prefs.ReadToken() is string token)
            {
                client = new SyncClient(prefs.ServiceAddress, token);
                ShowSync();
                await Refresh();
            }
            else { FillSavedPassword(); Say(""); Username.Focus(); }
        });
    }

    void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (Application.Current is App { EndingSession: true }) return;
        var choice = exitRequested ? CloseBehavior.Exit : prefs.WhenClosed;
        if (choice == CloseBehavior.Ask)
        {
            var prompt = new ClosePrompt(busy) { Owner = this };
            if (prompt.ShowDialog() != true) { e.Cancel = true; return; }
            choice = prompt.Choice;
            if (prompt.Remember.IsChecked == true) SaveCloseBehavior(choice);
        }
        if (choice == CloseBehavior.Background)
        {
            e.Cancel = true;
            Dispatcher.InvokeAsync(HideToTray);
        }
        else if (busy)
        {
            e.Cancel = true;
            exitRequested = true;
            Say("Forever Sync will exit when the current operation finishes.");
        }
    }

    void SaveCloseBehavior(CloseBehavior choice)
    {
        if (prefs.WhenClosed == choice) return;
        var previous = prefs.WhenClosed;
        prefs.WhenClosed = choice;
        try { prefs.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            prefs.WhenClosed = previous;
            Say("Could not save your close preference. Check that your settings folder is writable.", true);
        }
        ClosePicker.SelectedValue = prefs.WhenClosed.ToString();
    }

    void HideToTray()
    {
        if (!IsVisible) return;
        if (tray == null)
        {
            var resource = new Uri("/ForeverSync;component/Assets/ForeverSync.ico", UriKind.Relative);
            using var stream = Application.GetResourceStream(resource).Stream;
            using var source = new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Open Forever Sync", null, (_, _) => RestoreFromTray());
            menu.Items.Add("Exit Forever Sync", null, (_, _) => ExitFromTray());
            tray = new Forms.NotifyIcon {
                Text = "Forever Sync", Icon = (System.Drawing.Icon)source.Clone(), ContextMenuStrip = menu
            };
            tray.MouseDoubleClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) RestoreFromTray(); };
            tray.BalloonTipClicked += (_, _) => RestoreFromTray();
        }
        tray.Visible = true;
        Hide();
        if (!notified)
        {
            tray.ShowBalloonTip(4000, "Forever Sync is running in the background",
                "Double-click its tray icon to reopen it, or right-click for Exit.", Forms.ToolTipIcon.Info);
            notified = true;
        }
    }

    internal void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (tray != null) tray.Visible = false;
    }

    internal void ExitFromTray()
    {
        exitRequested = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        gameTimer.Stop();
        gameLifetime.Cancel();
        updateTimer.Stop();
        updateLifetime.Cancel();
        updateLifetime.Dispose();
        if (tray != null)
        {
            tray.Visible = false;
            tray.ContextMenuStrip?.Dispose();
            tray.Icon?.Dispose();
            tray.Dispose();
        }
        client?.Dispose();
        base.OnClosed(e);
    }

    void Say(string message, bool error = false)
    {
        Status.Text = message;
        Status.Foreground = error ? Brushes.Maroon : (Brush)FindResource("Muted");
    }

    void BeginWork(string message)
    {
        busy = true;
        RefreshUpdateButton();
        ControlsPanel.IsEnabled = SignOutButton.IsEnabled = false;
        BusyBar.IsIndeterminate = true;
        BusyBar.Value = 0;
        BusyBar.Visibility = Visibility.Visible;
        Say(message);
    }

    void EndWork()
    {
        busy = false;
        RefreshUpdateButton();
        ControlsPanel.IsEnabled = SignOutButton.IsEnabled = true;
        BusyBar.Visibility = Visibility.Collapsed;
        UploadDetail.Visibility = Visibility.Collapsed;
        UploadDetail.Text = "";
        if (exitRequested) _ = Dispatcher.InvokeAsync(Close);
        else QueueAutomaticInstall();
    }

    async Task Run(string message, Func<Task> work)
    {
        if (busy) return;
        BeginWork(message);
        try { await work(); }
        catch (SyncError e)
        {
            if (e.Status == HttpStatusCode.Unauthorized && SyncPanel.Visibility == Visibility.Visible) EndSession();
            else if (e.Status == HttpStatusCode.Conflict && SyncPanel.Visibility == Visibility.Visible)
            {
                haveCloudList = false;
                ShowAccount();
            }
            Say(e.Message, true);
        }
        catch (HttpRequestException) { Say("Could not reach the sync server. Check your connection and try again.", true); }
        catch (OperationCanceledException) { Say("The transfer timed out. Refresh the cloud copy before trying again.", true); }
        catch (Exception e) { Say(e.Message, true); }
        finally { EndWork(); }
    }

    void SwitchAuth_Click(object sender, RoutedEventArgs e)
    {
        register = !register;
        AuthTitle.Text = register ? "Create an account" : "Sign in";
        AuthIntro.Text = register ? "Create a Forever Sync login to use across your PCs." : "Use your Forever Sync account on each PC.";
        AuthButton.Content = register ? "Create account" : "Sign in";
        SwitchAuth.Content = register ? "Use an existing account" : "Create an account";
        FillSavedPassword();
        Say("");
    }

    bool IsSavedUser => string.Equals(Username.Text.Trim(), prefs.Username, StringComparison.OrdinalIgnoreCase);

    void FillSavedPassword()
    {
        var password = !register && IsSavedUser ? prefs.ReadPassword() : null;
        Password.Password = password ?? "";
        RememberPassword.IsChecked = passwordWasFilled = password != null;
    }

    void RememberPassword_Click(object sender, RoutedEventArgs e)
    {
        if (RememberPassword.IsChecked == true || !IsSavedUser || prefs.SavedPassword == null) return;
        var previous = prefs.SavedPassword;
        prefs.StorePassword(null);
        try { prefs.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            prefs.SavedPassword = previous;
            RememberPassword.IsChecked = true;
            Say("Could not remove the saved password. Check access to your Windows profile and try again.", true);
        }
    }

    async void Auth_Click(object sender, RoutedEventArgs e)
    {
        await Run(register ? "Creating your sync account…" : "Signing in…", async () =>
        {
            var connection = new SyncClient(prefs.ServiceAddress);
            Session session;
            try { session = await connection.Authenticate(register, Username.Text.Trim(), Password.Password); }
            catch { connection.Dispose(); throw; }
            client = connection;
            prefs.Username = session.Username;
            prefs.StoreToken(session.Token);
            prefs.StorePassword(RememberPassword.IsChecked == true ? Password.Password : null);
            Password.Clear();
            ShowSync();
            prefs.Save();
            await Refresh();
        });
    }

    void ShowSync()
    {
        AuthPanel.Visibility = Visibility.Collapsed;
        SyncPanel.Visibility = SignOutButton.Visibility = Visibility.Visible;
        UserLabel.Text = prefs.Username;
        PathLabel.Text = wtf ?? "Choose your WoW Forever installation or WTF folder.";
        ShowAccount();
    }

    void EndSession()
    {
        WatcherInfo.Text = "";
        shownMessage = null;
        client?.Dispose();
        client = null;
        cloud.Clear();
        haveCloudList = false;
        LegacyRestoreButton.ContextMenu = null;
        LegacyRestoreButton.Visibility = Visibility.Collapsed;
        prefs.SavedToken = null;
        prefs.LastAccount = null;
        SyncPanel.Visibility = SignOutButton.Visibility = Visibility.Collapsed;
        AuthPanel.Visibility = Visibility.Visible;
        UserLabel.Text = "";
        if (register) SwitchAuth_Click(this, new RoutedEventArgs());
        else FillSavedPassword();
        prefs.Save();
    }

    async void SignOut_Click(object sender, RoutedEventArgs e)
    {
        await Run("Signing out…", async () =>
        {
            try { await client!.Logout(); }
            finally { EndSession(); }
            Say("Signed out.");
        });
    }

    async void Detect_Click(object sender, RoutedEventArgs e)
    {
        await Run("Looking for WoW Forever…", async () =>
        {
            var found = await Task.Run(() => GameFolders.Detect(prefs.Wtf));
            if (found == null) { Say("No installation found. Use Browse to select the game or WTF folder."); return; }
            await ChooseFolder(found);
        });
    }

    async void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Select World of Warcraft, _forever_, or WTF" };
        if (wtf != null && Directory.Exists(wtf)) dialog.InitialDirectory = wtf;
        if (dialog.ShowDialog(this) != true) return;
        await Run("Reading the installation…", async () =>
        {
            var found = GameFolders.Resolve(dialog.FolderName);
            if (found == null) throw new IOException("Choose the World of Warcraft, _forever_, or WTF folder for WoW Forever.");
            await ChooseFolder(found);
        });
    }

    async Task ChooseFolder(string path)
    {
        WatcherInfo.Text = "";
        shownMessage = null;
        wtf = prefs.Wtf = path;
        prefs.Save();
        await Refresh();
    }

    async void Refresh_Click(object sender, RoutedEventArgs e) => await Run("Checking cloud settings…", Refresh);

    async Task Refresh()
    {
        haveCloudList = false;
        cloud.Clear();
        PathLabel.Text = wtf ?? "Choose your WoW Forever installation or WTF folder.";
        ShowAccount();
        cloud = (await client!.List()).ToDictionary(a => a.Name, StringComparer.OrdinalIgnoreCase);
        haveCloudList = true;
        ShowAccount();
        Say("");
    }

    void ShowLegacyCopies(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = LegacyRestoreButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var name in cloud.Keys.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(name, AccountArchive.WholeFolder)) continue;
            var item = new MenuItem { Header = new TextBlock { Text = name } };
            item.Click += async (_, _) => await Download(name);
            menu.Items.Add(item);
        }
        LegacyRestoreButton.ContextMenu = menu;
        menu.IsOpen = true;
    }

    void ShowAccount()
    {
        var remote = cloud.GetValueOrDefault(AccountArchive.WholeFolder);
        UploadButton.IsEnabled = haveCloudList && Directory.Exists(wtf);
        DownloadButton.IsEnabled = haveCloudList && wtf != null && remote != null;
        LegacyRestoreButton.Visibility = haveCloudList && wtf != null && cloud.Keys.Any(name =>
            !StringComparer.OrdinalIgnoreCase.Equals(name, AccountArchive.WholeFolder)) ? Visibility.Visible : Visibility.Collapsed;
        TransferTitle.Text = remote != null ? "Choose a sync direction" : "Sync settings";
        CloudInfo.Text = !haveCloudList ? "Refresh to check the cloud copy."
            : remote != null ? $"Cloud revision {remote.Revision} · {remote.Updated.ToLocalTime():g} · {remote.Device} · {Size(remote.Bytes)}"
            : "No whole-folder cloud copy yet. Upload from the PC with the settings you want to keep.";
    }

    static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1048576 => $"{bytes / 1024d:0.#} KiB",
        _ => $"{bytes / 1048576d:0.0} MiB"
    };

    void ShowUploadProgress(long sent, long total)
    {
        var percent = total > 0 ? 100d * sent / total : 0;
        BusyBar.IsIndeterminate = false;
        UploadDetail.Text = $"{(int)percent}% · {Size(sent)} of {Size(total)} sent · {Size(total - sent)} remaining";
        UploadDetail.Visibility = Visibility.Visible;
        BusyBar.Value = percent;
        if (!exitRequested && sent == 0) Say("Uploading account settings…");
        if (!exitRequested && sent == total) Say("Waiting for the server to confirm the upload…");
    }
    bool Confirm(string title, string detail) => MessageBox.Show(this, detail, title, MessageBoxButton.OKCancel,
        MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK;

    Action<long, long> UploadProgress()
    {
        var updates = Stopwatch.StartNew();
        return (sent, total) =>
        {
            if (sent != 0 && sent != total && updates.ElapsedMilliseconds < 100) return;
            Dispatcher.Invoke(() => ShowUploadProgress(sent, total));
            updates.Restart();
        };
    }

    async void Upload_Click(object sender, RoutedEventArgs e)
    {
        const string name = AccountArchive.WholeFolder;
        if (wtf == null || !haveCloudList || !Directory.Exists(wtf)) return;
        var existing = cloud.GetValueOrDefault(name);
        if (existing != null && !Confirm("Replace the cloud copy?",
            $"Upload the entire WTF folder from this PC and replace cloud revision {existing.Revision} from {existing.Device}?")) return;
        await Run("Packing the WTF folder…", async () =>
        {
            using var history = await GameExitSync.OpenForTransfer(GameExitSync.Journal(prefs, wtf));
            string temp = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                await Task.Run(() => AccountArchive.PackAccount(wtf, name, temp));
                var result = await client!.Upload(name, existing?.Revision ?? 0, temp, UploadProgress());
                history.Record(result.Revision, await Task.Run(() => GameExitSync.ContentHash(temp)));
                cloud[name] = result;
                prefs.LastAccount = name;
                prefs.Wtf = wtf;
                prefs.Save();
                ShowAccount();
                Say($"Uploaded the WTF folder. Cloud revision {result.Revision} is ready on your other PCs.");
            }
            finally { File.Delete(temp); }
        });
    }

    async void Download_Click(object sender, RoutedEventArgs e) => await Download(AccountArchive.WholeFolder);

    async Task Download(string name)
    {
        if (busy || wtf == null || !haveCloudList || !cloud.TryGetValue(name, out var remote)) return;
        bool whole = name == AccountArchive.WholeFolder;
        string label = whole ? "the entire WTF folder" : name;
        var detail = $"Download revision {remote.Revision} of {label} from {remote.Device} to this PC?";
        if (whole) detail += "\n\nThis replaces settings for every account and this PC's game settings. Your current WTF folder will be kept as a local backup.";
        else if (Directory.Exists(Path.Combine(wtf, "Account", name))) detail += "\n\nYour current account folder will be saved as a local backup before replacement.";
        if (!Confirm("Download account settings?", detail)) return;
        await Run("Downloading and checking account settings…", async () =>
        {
            using var history = await GameExitSync.OpenForTransfer(GameExitSync.Journal(prefs, wtf));
            GameFolders.RequireGameClosed(wtf);
            string temp = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                await client!.Download(remote, temp);
                string? backup = await Task.Run(() => AccountArchive.Restore(wtf, name, temp));
                if (whole) history.Record(remote.Revision, await Task.Run(() => GameExitSync.ContentHash(temp)));
                else history.Reset();
                prefs.LastAccount = name;
                prefs.Wtf = wtf;
                prefs.Save();
                ShowAccount();
                Say(backup == null ? $"Downloaded {label}. You can open WoW Forever." : $"Downloaded {label}. Previous settings saved in {backup}");
            }
            finally { File.Delete(temp); }
        });
    }
}
