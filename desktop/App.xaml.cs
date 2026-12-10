using System.Windows;

namespace ForeverSync;

public partial class App : Application
{
    internal bool EndingSession { get; private set; }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        EndingSession = !e.Cancel;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--install-service"] or ["--remove-service"])
        {
            try { ServiceSetup.Configure(e.Args[0] == "--install-service"); Shutdown(0); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Forever Sync service setup"); Shutdown(1); }
            return;
        }
        if (e.Args is ["--service"])
        {
            using var service = new GameWatchService();
            System.ServiceProcess.ServiceBase.Run(service);
            Shutdown();
            return;
        }
        if (MainWindow == null) new MainWindow().Show();
    }
}
