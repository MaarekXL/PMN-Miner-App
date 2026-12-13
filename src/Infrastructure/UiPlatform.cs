using System.Windows;
using System.Windows.Threading;

namespace PmnMinerApp.Infrastructure;

internal static class UiPlatform
{
    internal static bool IsAvailable => Application.Current?.Dispatcher is { HasShutdownStarted: false };

    internal static void Post(Action action, bool background = false)
    {
        if (Application.Current?.Dispatcher is { HasShutdownStarted: false } dispatcher)
            dispatcher.BeginInvoke(background ? DispatcherPriority.Background : DispatcherPriority.Normal, action);
    }

    internal static async Task InvokeAsync(Action action)
    {
        if (Application.Current?.Dispatcher is { HasShutdownStarted: false } dispatcher)
            await dispatcher.InvokeAsync(action);
    }

    internal static string Text(string key) => Application.Current.TryFindResource(key) as string ?? key;

    internal static void SetLanguage(string language)
    {
        var dictionaries = Application.Current.Resources.MergedDictionaries;
        var current = dictionaries.FirstOrDefault(x => x.Source?.OriginalString.Contains("Strings.", StringComparison.OrdinalIgnoreCase) == true);
        if (current is not null) dictionaries.Remove(current);
        dictionaries.Add(new ResourceDictionary { Source = new Uri($"/PmnMinerApp;component/Resources/Strings.{language}.xaml", UriKind.Relative) });
    }

    internal static Task CopyAsync(string text)
    {
        Clipboard.SetText(text);
        return Task.CompletedTask;
    }

    internal static Task<string?> PasteAsync() =>
        Task.FromResult(Clipboard.ContainsText() ? Clipboard.GetText() : null);
}
