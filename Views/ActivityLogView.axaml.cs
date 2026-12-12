using Avalonia.Controls;
using FitsCalibrator.Views.Tabs;

namespace FitsCalibrator.Views;

/// <summary>The Activity Log in a window of its own (Run tab → Pop Out). Shares the Run tab's lines.</summary>
public partial class ActivityLogView : UserControl
{
    public ActivityLogView()
    {
        InitializeComponent();
        AutoScroll.Attach(ActivityList);
        // Open at the newest line.
        ActivityList.Loaded += (_, _) =>
        {
            int n = ActivityList.ItemCount;
            if (n > 0) ActivityList.ScrollIntoView(n - 1);
        };
    }
}
