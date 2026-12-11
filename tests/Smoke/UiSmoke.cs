using System.IO;
using System.Windows;
using System.Windows.Controls;
using ForeverSync;

internal static class UiSmoke
{
    public static Task Run(string root, string wtf, string endpoint, string username, string password)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = new App();
                app.InitializeComponent();
                var profile = Path.Combine(root, "ui-profile");
                var prefs = Preferences.Load(profile, endpoint);
                prefs.Updates = UpdateBehavior.Manual;
                prefs.Username = username;
                prefs.Wtf = wtf;
                var window = new MainWindow(prefs) {
                    WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000,
                    ShowInTaskbar = false, ShowActivated = false
                };
                bool started = false;
                window.ContentRendered += async (_, _) =>
                {
                    if (started) return;
                    started = true;
                    try
                    {
                        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
                        async Task Wait(Func<bool> until)
                        {
                            for (int i = 0; i < 200; i++)
                            {
                                if (until()) return;
                                await Task.Delay(50);
                            }
                            throw new TimeoutException("Desktop state: " + Control<TextBlock>("Status").Text);
                        }
                        void Click(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await Wait(() => Control<Button>("AuthButton").IsEnabled);
                        var remember = Control<CheckBox>("RememberPassword");
                        var passwordBox = Control<PasswordBox>("Password");
                        if (remember.IsChecked != false || window.FindName("Endpoint") != null) throw new Exception("Unexpected sign-in defaults");
                        Click("SwitchAuth");
                        if (Control<TextBlock>("AuthTitle").Text != "Create an account") throw new Exception("Registration form missing");
                        Click("SwitchAuth");
                        passwordBox.Password = password;
                        remember.IsChecked = true;
                        Click("AuthButton");
                        await Wait(() => Control<Button>("UploadButton").IsVisible && Control<Button>("UploadButton").IsEnabled);
                        if (!Control<Button>("UploadButton").IsEnabled ||
                            Control<TextBlock>("TransferTitle").Text != "Sync settings" ||
                            Control<TextBlock>("PathLabel").Text != wtf) throw new Exception("Desktop sync state incorrect");
                        if (window.FindName("AccountPicker") != null || !Control<Button>("LegacyRestoreButton").IsVisible)
                            throw new Exception("Unexpected whole-folder sync or legacy recovery controls.");
                        Click("LegacyRestoreButton");
                        var menu = Control<Button>("LegacyRestoreButton").ContextMenu!;
                        if (!menu.Items.OfType<MenuItem>().Any(item => (item.Header as TextBlock)?.Text == "12345678#1"))
                            throw new Exception("Legacy recovery copy missing.");
                        menu.IsOpen = false;
                        if (!Control<Button>("UploadButton").IsEnabled || Control<Button>("DownloadButton").IsEnabled)
                            throw new Exception("Expected a local account with no cloud copy");
                        var bar = Control<ProgressBar>("BusyBar");
                        var detail = Control<TextBlock>("UploadDetail");
                        bool displayedComplete = false;
                        bar.ValueChanged += (_, change) =>
                        {
                            if (change.NewValue == 100 && !bar.IsIndeterminate && detail.IsVisible &&
                                detail.Text.Contains("100%") && detail.Text.Contains("0 B remaining"))
                                displayedComplete = true;
                        };
                        Click("UploadButton");
                        await Wait(() => Control<Button>("DownloadButton").IsEnabled && !bar.IsVisible);
                        if (!displayedComplete || detail.IsVisible || !Control<TextBlock>("Status").Text.StartsWith("Uploaded the WTF folder"))
                            throw new Exception("Desktop upload progress or completion status incorrect");
                        // Simulate a game session in the test folder, then accept the desktop watcher prompt.
                        await GameExitSync.Poll(prefs, null, default, _ => true);
                        File.AppendAllText(Path.Combine(wtf, "Config.wtf"), "\nSET watcherTest 1");
                        displayedComplete = false;
                        int confirmations = 0;
                        bool guardedTransfer = false;
                        bar.ValueChanged += (_, change) =>
                        {
                            if (change.NewValue == 100 && !Control<Button>("UploadButton").IsEnabled &&
                                !Control<Button>("SignOutButton").IsEnabled) guardedTransfer = true;
                        };
                        await window.CheckGame(() => { confirmations++; return true; });
                        if (confirmations != 1 || !displayedComplete || !guardedTransfer || bar.IsVisible ||
                            !Control<TextBlock>("Status").Text.Contains("after WoW closed (revision 2)") ||
                            !Control<TextBlock>("CloudInfo").Text.StartsWith("Cloud revision 2"))
                            throw new Exception("Accepted exit upload failed to show progress and the confirmed cloud revision.");
                        await window.CheckGame(() => throw new Exception("Prompted twice for one game exit"));
                        Click("SignOutButton");
                        await Wait(() => Control<Button>("AuthButton").IsVisible && Control<Button>("AuthButton").IsEnabled);
                        var saved = Preferences.Load(profile, endpoint);
                        var json = File.ReadAllText(Path.Combine(profile, "settings.json"));
                        if (saved.ReadToken() != null || saved.ReadPassword() != password || remember.IsChecked != true ||
                            passwordBox.Password != password || json.Contains("\"" + password + "\"") || json.Contains(endpoint))
                            throw new Exception("Saved-password round trip failed");
                        var usernameBox = Control<TextBox>("Username");
                        usernameBox.Text = username + "_other";
                        if (passwordBox.Password.Length > 0 || remember.IsChecked == true) throw new Exception("Password offered to another user");
                        usernameBox.Text = username;
                        Click("SwitchAuth");
                        if (passwordBox.Password.Length > 0) throw new Exception("Registration suggested an existing password");
                        Click("SwitchAuth");
                        if (passwordBox.Password != password) throw new Exception("Remembered login missing");
                        remember.IsChecked = false;
                        remember.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                        if (Preferences.Load(profile, endpoint).SavedPassword != null) throw new Exception("Unchecking did not forget password");
                        usernameBox.Text = username + "_other";
                        if (passwordBox.Password.Length > 0) throw new Exception("Forgotten password remained in another login form");
                        usernameBox.Text = username;
                        passwordBox.Password = password;
                        Click("AuthButton");
                        await Wait(() => Control<Button>("DownloadButton").IsVisible && Control<Button>("DownloadButton").IsEnabled);
                        if (Preferences.Load(profile, endpoint).SavedPassword != null) throw new Exception("Password saved without consent");
                        Click("SignOutButton");
                        await Wait(() => Control<Button>("AuthButton").IsVisible && Control<Button>("AuthButton").IsEnabled);
                        TestLegacyProfile(profile, endpoint);
                        await TestClosing(window, profile, endpoint);
                        done.TrySetResult();
                    }
                    catch (Exception e) { done.TrySetException(e); }
                    finally { prefs.WhenClosed = CloseBehavior.Exit; app.Shutdown(); }
                };
                app.Run(window);
            }
            catch (Exception e) { done.TrySetException(e); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    static async Task TestClosing(MainWindow window, string profile, string endpoint)
    {
        var picker = (ComboBox)window.FindName("ClosePicker");
        if ((string)picker.SelectedValue != "Ask") throw new Exception("Expected close prompt by default");

        void AnswerPrompt(Action<ClosePrompt> answer)
        {
            window.Dispatcher.InvokeAsync(() => answer(window.OwnedWindows.OfType<ClosePrompt>().Single()));
            window.Close();
        }
        AnswerPrompt(prompt => prompt.Close());
        if (!window.IsVisible) throw new Exception("Dismissing the prompt closed the app");
        AnswerPrompt(prompt =>
        {
            prompt.Remember.IsChecked = true;
            prompt.BackgroundButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
        await window.Dispatcher.InvokeAsync(() => { });
        if (window.IsVisible || Preferences.Load(profile, endpoint).WhenClosed != CloseBehavior.Background)
            throw new Exception("Background choice was not applied or remembered");
        window.RestoreFromTray();
        if (!window.IsVisible) throw new Exception("Tray restore failed");
        window.Close();
        await window.Dispatcher.InvokeAsync(() => { });
        if (window.IsVisible) throw new Exception("Remembered background behavior failed");
        window.RestoreFromTray();
        picker.SelectedValue = "Exit";
        if (Preferences.Load(profile, endpoint).WhenClosed != CloseBehavior.Exit)
            throw new Exception("Could not change the remembered behavior from the sidebar");
        picker.SelectedValue = "Ask";
        bool closed = false;
        window.Closed += (_, _) => closed = true;
        // Tray Exit must bypass the Ask preference.
        window.ExitFromTray();
        if (!closed) throw new Exception("Tray exit failed");
    }

    static void TestLegacyProfile(string profile, string endpoint)
    {
        var prefs = Preferences.Load(profile, endpoint);
        prefs.StoreToken("test-session");
        string file = Path.Combine(profile, "settings.json");
        void WriteOldProfile(string address) => File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(
            new { Endpoint = address, prefs.Username, prefs.SavedToken }));
        WriteOldProfile(endpoint);
        if (Preferences.Load(profile, endpoint).ReadToken() != "test-session" || File.ReadAllText(file).Contains(endpoint))
            throw new Exception("Upgrade lost the existing session or retained the old address");
        WriteOldProfile("https://other.example/api.php");
        if (Preferences.Load(profile, endpoint).ReadToken() != null)
            throw new Exception("Upgrade retained a different service's session");
    }
}
