using System.Windows;
using System.Windows.Input;

namespace ForeverSync;

internal partial class ClosePrompt : Window
{
    internal CloseBehavior Choice { get; private set; }

    internal ClosePrompt(bool busy)
    {
        InitializeComponent();
        if (busy) Detail.Text = "An operation is in progress. Keep it running in the system tray, or exit when it finishes.";
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) DialogResult = false; };
    }

    void Background_Click(object sender, RoutedEventArgs e) => Choose(CloseBehavior.Background);
    void Exit_Click(object sender, RoutedEventArgs e) => Choose(CloseBehavior.Exit);

    void Choose(CloseBehavior choice)
    {
        Choice = choice;
        DialogResult = true;
    }
}
