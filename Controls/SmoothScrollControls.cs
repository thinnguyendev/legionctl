using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace LegionCtl.Controls;

public sealed class SmoothSlider : Slider
{
    protected override void OnPointerWheelChanged(PointerRoutedEventArgs e)
    {
        // Leave e.Handled = false without calling base so parent ScrollViewer scrolls seamlessly
        e.Handled = false;
    }
}

public sealed class SmoothNumberBox : NumberBox
{
    public SmoothNumberBox()
    {
        Loaded += (_, _) => DisableInnerScrollTraps(this);
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        DisableInnerScrollTraps(this);
    }

    protected override void OnPointerWheelChanged(PointerRoutedEventArgs e)
    {
        // Prevent NumberBox wheel capture from interrupting page scrolling
        e.Handled = false;
    }

    private static void DisableInnerScrollTraps(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer sv)
            {
                sv.VerticalScrollMode = ScrollMode.Disabled;
                sv.HorizontalScrollMode = ScrollMode.Disabled;
                sv.IsVerticalScrollChainingEnabled = true;
                sv.IsHorizontalScrollChainingEnabled = true;
            }
            else if (child is TextBox tb)
            {
                ScrollViewer.SetVerticalScrollMode(tb, ScrollMode.Disabled);
                ScrollViewer.SetHorizontalScrollMode(tb, ScrollMode.Disabled);
                ScrollViewer.SetIsVerticalScrollChainingEnabled(tb, true);
                tb.AddHandler(PointerWheelChangedEvent, new PointerEventHandler((_, args) => args.Handled = false), true);
            }
            DisableInnerScrollTraps(child);
        }
    }
}
