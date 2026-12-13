using Avalonia.Controls;
using Avalonia.Interactivity;

namespace PmnMinerApp;

public partial class LogGroupWindow : Window
{
    internal LogGroupWindow(string text)
    {
        InitializeComponent();
        Messages.Text = text;
    }
    private void Close_Click(object? sender, RoutedEventArgs e) => Close();
}
