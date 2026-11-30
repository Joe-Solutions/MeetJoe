using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Threading;

namespace MeetJoe.App.Controls;

/// <summary>
/// Lifts a control above the software keyboard using Avalonia's <see cref="IInputPane"/>.
/// </summary>
public static class KeyboardAvoidance
{
    public static readonly AttachedProperty<bool> EnableProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("Enable", typeof(KeyboardAvoidance));

    private static readonly ConditionalWeakTable<Control, PaneSubscription> Subs = new();

    private sealed class MarginBox(Thickness value)
    {
        public Thickness Value { get; } = value;
    }

    private static readonly ConditionalWeakTable<Control, MarginBox> BaseMargins = new();

    static KeyboardAvoidance()
    {
        EnableProperty.Changed.AddClassHandler<Control>(OnEnableChanged);
    }

    public static void SetEnable(Control element, bool value) => element.SetValue(EnableProperty, value);
    public static bool GetEnable(Control element) => element.GetValue(EnableProperty);

    private static void OnEnableChanged(Control control, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.GetNewValue<bool>())
            control.AttachedToVisualTree += OnAttached;
        else
        {
            control.AttachedToVisualTree -= OnAttached;
            control.DetachedFromVisualTree -= OnDetached;
            Unsubscribe(control);
            RestoreMargin(control);
        }
    }

    private static void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is not Control control) return;
        control.DetachedFromVisualTree += OnDetached;
        Subscribe(control);
    }

    private static void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is not Control control) return;
        Unsubscribe(control);
        RestoreMargin(control);
    }

    private static void Subscribe(Control control)
    {
        Unsubscribe(control);
        RestoreMargin(control);
        var top = TopLevel.GetTopLevel(control);
        var pane = top?.InputPane;
        if (pane is null) return;

        BaseMargins.Add(control, new MarginBox(control.Margin));

        void Handler(object? _, InputPaneStateEventArgs args)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!GetEnable(control)) return;
                var height = args.NewState == InputPaneState.Open
                    ? Math.Max(0, args.EndRect.Height)
                    : 0;
                ApplyBottomLift(control, height);
            });
        }

        pane.StateChanged += Handler;
        Subs.Add(control, new PaneSubscription(pane, Handler));

        if (pane.State == InputPaneState.Open)
            ApplyBottomLift(control, Math.Max(0, pane.OccludedRect.Height));
    }

    private static void ApplyBottomLift(Control control, double height)
    {
        if (!BaseMargins.TryGetValue(control, out var box))
            box = new MarginBox(control.Margin);
        var baseMargin = box.Value;
        control.Margin = new Thickness(
            baseMargin.Left,
            baseMargin.Top,
            baseMargin.Right,
            baseMargin.Bottom + height);
    }

    private static void RestoreMargin(Control control)
    {
        if (!BaseMargins.TryGetValue(control, out var box)) return;
        control.Margin = box.Value;
        BaseMargins.Remove(control);
    }

    private static void Unsubscribe(Control control)
    {
        if (!Subs.TryGetValue(control, out var sub)) return;
        sub.Pane.StateChanged -= sub.Handler;
        Subs.Remove(control);
    }

    private sealed class PaneSubscription(IInputPane pane, EventHandler<InputPaneStateEventArgs> handler)
    {
        public IInputPane Pane { get; } = pane;
        public EventHandler<InputPaneStateEventArgs> Handler { get; } = handler;
    }
}
