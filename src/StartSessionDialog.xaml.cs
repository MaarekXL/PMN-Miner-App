using System.Windows;
using PmnMinerApp.Infrastructure;

namespace PmnMinerApp;

public partial class StartSessionDialog : Window
{
    internal StartSessionDialog(string detail, bool canResume)
    {
        InitializeComponent();
        WindowsAppearance.UseDarkCaption(this);
        SessionDetail.Text = detail;
        ResumeSession.Visibility = canResume ? Visibility.Visible : Visibility.Collapsed;
    }

    internal bool? CreateNewSession { get; private set; }

    private void CreateSession_Click(object sender, RoutedEventArgs e)
    {
        CreateNewSession = true;
        DialogResult = true;
    }

    private void ResumeSession_Click(object sender, RoutedEventArgs e)
    {
        CreateNewSession = false;
        DialogResult = true;
    }
}
