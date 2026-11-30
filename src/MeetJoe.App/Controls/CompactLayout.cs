using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace MeetJoe.App.Controls;

/// <summary>
/// Collapses fixed-width master/detail columns on phone so the page cannot scroll sideways.
/// Bind <see cref="IsCompactProperty"/> and set <see cref="DesktopColumnsProperty"/> (e.g. "300,*,Auto").
/// When compact, columns become "*,0,0" (or matching zero-width trailers).
/// </summary>
public static class CompactLayout
{
    public static readonly AttachedProperty<bool> IsCompactProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsCompact", typeof(CompactLayout));

    public static readonly AttachedProperty<string?> DesktopColumnsProperty =
        AvaloniaProperty.RegisterAttached<Control, string?>("DesktopColumns", typeof(CompactLayout));

    static CompactLayout()
    {
        IsCompactProperty.Changed.AddClassHandler<Grid>(OnChanged);
        DesktopColumnsProperty.Changed.AddClassHandler<Grid>(OnChanged);
    }

    public static void SetIsCompact(AvaloniaObject element, bool value) =>
        element.SetValue(IsCompactProperty, value);

    public static bool GetIsCompact(AvaloniaObject element) =>
        element.GetValue(IsCompactProperty);

    public static void SetDesktopColumns(AvaloniaObject element, string? value) =>
        element.SetValue(DesktopColumnsProperty, value);

    public static string? GetDesktopColumns(AvaloniaObject element) =>
        element.GetValue(DesktopColumnsProperty);

    private static void OnChanged(Grid grid, AvaloniaPropertyChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(() => Apply(grid), DispatcherPriority.Loaded);
    }

    private static void Apply(Grid grid)
    {
        var desktop = GetDesktopColumns(grid);
        if (string.IsNullOrWhiteSpace(desktop)) return;

        var compact = GetIsCompact(grid);
        if (!compact)
        {
            grid.ColumnDefinitions = new ColumnDefinitions(desktop);
            return;
        }

        var parts = desktop.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return;
        // First column takes the phone width; any extra columns collapse to zero.
        var compactDef = parts.Length == 1
            ? "*"
            : "*," + string.Join(",", Enumerable.Repeat("0", parts.Length - 1));
        grid.ColumnDefinitions = new ColumnDefinitions(compactDef);
    }
}
