using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Threading;

namespace PmnMinerApp.Infrastructure;

internal static class UiPlatform
{
    private static ResourceDictionary? _translations;
    private static volatile bool _exiting;

    internal static void Exit() => _exiting = true;

    internal static bool IsAvailable => Application.Current is not null && !_exiting;

    internal static void Post(Action action, bool background = false)
    {
        if (IsAvailable)
            Dispatcher.UIThread.Post(action, background ? DispatcherPriority.Background : DispatcherPriority.Normal);
    }

    internal static async Task InvokeAsync(Action action)
    {
        if (IsAvailable) await Dispatcher.UIThread.InvokeAsync(action);
    }

    internal static string Text(string key) =>
        Application.Current!.TryGetResource(key, null, out var value) && value is string text ? text : key;

    internal static void SetLanguage(string language)
    {
        var name = $"Strings.{language}.xaml";
        using var stream = typeof(UiPlatform).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Missing language resource {name}");
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var translated = new ResourceDictionary();
        foreach (var element in XElement.Load(stream).Elements())
        {
            if (element.Attribute(xaml + "Key") is { } key) translated[key.Value] = element.Value;
        }

        var dictionaries = Application.Current!.Resources.MergedDictionaries;
        dictionaries.Add(translated);
        if (_translations is not null) dictionaries.Remove(_translations);
        _translations = translated;
    }

    private static IClipboard Clipboard =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow?.Clipboard
        ?? throw new InvalidOperationException("Clipboard unavailable.");

    internal static Task CopyAsync(string text) => Clipboard.SetTextAsync(text);
    internal static Task<string?> PasteAsync() => Clipboard.TryGetTextAsync();
}
