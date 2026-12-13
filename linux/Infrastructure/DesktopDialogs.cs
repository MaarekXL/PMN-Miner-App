using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Media;

namespace PmnMinerApp.Infrastructure;

internal static class DesktopDialogs
{
    internal static async Task<string?> SavePathAsync(Window owner, string title, string name, string extension)
    {
        if (!owner.StorageProvider.CanSave) return null;
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = name,
            DefaultExtension = extension,
            FileTypeChoices = [new FilePickerFileType($"*.{extension}") { Patterns = [$"*.{extension}"] }]
        });
        return file?.TryGetLocalPath();
    }

    internal static Task<bool> ShowAsync(Window owner, string message, string title, bool confirm = false)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8
        };
        var dismiss = new Button { Content = confirm ? UiPlatform.Text("DialogNo") : UiPlatform.Text("Close"),
            IsCancel = true, IsDefault = true, MinWidth = 72 };
        dismiss.Click += (_, _) => dialog.Close(false);
        buttons.Children.Add(dismiss);
        if (confirm)
        {
            var accept = new Button { Content = UiPlatform.Text("DialogYes"), MinWidth = 72 };
            accept.Click += (_, _) => dialog.Close(true);
            buttons.Children.Add(accept);
        }

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 16,
            Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, buttons }
        };
        return dialog.ShowDialog<bool>(owner);
    }
}
