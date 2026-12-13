using Avalonia.Controls;
using Avalonia.Interactivity;

namespace PmnMinerApp;

public partial class StartSessionDialog : Window
{
    internal StartSessionDialog(string detail, bool canResume)
    {
        InitializeComponent();
        SessionDetail.Text = detail;
        ResumeSession.IsVisible = canResume;
    }

    private void CreateSession_Click(object? sender, RoutedEventArgs e) => Close(true);
    private void ResumeSession_Click(object? sender, RoutedEventArgs e) => Close(false);
    private void Close_Click(object? sender, RoutedEventArgs e) => Close();
}
