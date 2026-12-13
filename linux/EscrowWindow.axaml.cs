using Avalonia.Controls;
using Avalonia.Interactivity;
namespace PmnMinerApp;
public partial class EscrowWindow : Window
{
    public EscrowWindow()
    {
        InitializeComponent();
    }
    private void Close_Click(object? sender, RoutedEventArgs e) => Close();

}
