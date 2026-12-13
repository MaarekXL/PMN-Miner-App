using Avalonia.Data.Converters;

namespace PmnMinerApp.Infrastructure;

internal static class ViewConverters
{
    public static FuncValueConverter<int, bool> IsZero { get; } = new(value => value == 0);
    public static FuncValueConverter<object, bool> HasValue { get; } =
        new(value => value is string text ? text.Length > 0 : value is not null);
}
