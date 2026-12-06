using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace WTReplay.Desktop;

public sealed class PagedCalendarDatePicker : CalendarDatePicker
{
    private CalendarView? calendar;
    private int wheelDelta;

    public PagedCalendarDatePicker()
    {
        IsGroupLabelVisible = true;
        IsOutOfScopeEnabled = true;
        Opened += CalendarOpened;
    }

    private void CalendarOpened(object? sender, object args)
    {
        wheelDelta = 0;
        calendar = GetTemplateChild("CalendarView") as CalendarView;
        if (calendar == null) return;
        calendar.ApplyTemplate();
        calendar.RemoveHandler(PointerWheelChangedEvent, new PointerEventHandler(CalendarWheelChanged));
        calendar.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(CalendarWheelChanged), true);
        foreach (var name in new[] { "MonthViewScrollViewer", "YearViewScrollViewer", "DecadeViewScrollViewer" })
        {
            var viewer = FindPart<ScrollViewer>(calendar, name);
            if (viewer == null) continue;
            // Keep native arrow and keyboard navigation while preventing partial-week panning.
            viewer.VerticalScrollMode = ScrollMode.Disabled;
            viewer.HorizontalScrollMode = ScrollMode.Disabled;
            viewer.IsScrollInertiaEnabled = false;
            viewer.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        }
    }

    private void CalendarWheelChanged(object sender, PointerRoutedEventArgs args)
    {
        if (calendar == null) return;
        args.Handled = true;
        var properties = args.GetCurrentPoint(calendar).Properties;
        if (properties.IsHorizontalMouseWheel || properties.MouseWheelDelta == 0) return;
        int delta = properties.MouseWheelDelta;
        if (Math.Sign(wheelDelta) != Math.Sign(delta)) wheelDelta = 0;
        wheelDelta += delta;
        if (Math.Abs(wheelDelta) < 120) return;
        var button = FindPart<Button>(calendar, wheelDelta > 0 ? "PreviousButton" : "NextButton");
        wheelDelta = 0;
        // Use the calendar's own paging action so its month header and keyboard focus stay in sync.
        if (button?.IsEnabled == true)
            ((IInvokeProvider)new ButtonAutomationPeer(button)).Invoke();
    }

    private static T? FindPart<T>(DependencyObject parent, string name) where T : FrameworkElement
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T part && part.Name == name) return part;
            if (FindPart<T>(child, name) is T descendant) return descendant;
        }
        return null;
    }
}
