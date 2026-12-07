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
        if (MainWindow == null) new MainWindow().Show();
    }
}
