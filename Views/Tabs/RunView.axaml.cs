using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace FitsCalibrator.Views.Tabs;

public partial class RunView : UserControl
{
    public RunView()
    {
        InitializeComponent();
        AutoScroll.Attach(ActivityList);
        AutoScroll.Attach(ErrorList);
        Root.SizeChanged += (_, _) => FitFolders();
        RunControls.SizeChanged += (_, _) => FitFolders();
        StatusBox.SizeChanged += (_, _) => FitFolders();
        FoldersContent.SizeChanged += (_, _) => FitFolders();
    }

    /// <summary>Keeps the logs in view: the folders area gets what the run controls, the status line and a
    /// minimum for the logs leave, and scrolls beyond that. In a small window the two logs share the space.</summary>
    private void FitFolders()
    {
        const double logsWanted = 250, logsLeast = 130, foldersLeast = 60;
        double free = Root.Bounds.Height - RunControls.Bounds.Height - StatusBox.Bounds.Height - StatusBox.Margin.Top - StatusBox.Margin.Bottom - FoldersBox.Margin.Bottom - 1;
        if (free <= 0) return;
        double folders = System.Math.Max(foldersLeast, free - (free > 2 * logsWanted ? logsWanted : logsLeast));
        FoldersScroll.MaxHeight = folders;
        double logs = free - System.Math.Min(folders, FoldersContent.DesiredSize.Height);
        Logs.RowDefinitions[1].Height = new GridLength(System.Math.Clamp((logs - 75) / 2, 25, 130));
    }

    private Window? _logWindow;

    /// <summary>Opens the Activity Log in its own window (one at a time; a second click brings it to the front).</summary>
    private void OnPopOutLogClick(object? sender, RoutedEventArgs e)
    {
        if (_logWindow is not null)
        {
            if (_logWindow.WindowState == WindowState.Minimized) _logWindow.WindowState = WindowState.Normal;
            _logWindow.Activate();
            return;
        }
        var owner = TopLevel.GetTopLevel(this) as Window;
        _logWindow = new Window
        {
            Title = "FITS Calibrator — Activity Log",
            Width = 1000,
            Height = 600,
            MinWidth = 400,
            MinHeight = 200,
            Icon = owner?.Icon,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new FitsCalibrator.Views.ActivityLogView { DataContext = DataContext },
        };
        _logWindow.Closed += (_, _) => _logWindow = null;
        if (owner is not null) _logWindow.Show(owner); else _logWindow.Show();
    }
}

/// <summary>Keeps a log ListBox scrolled to its newest line as lines are added.</summary>
internal static class AutoScroll
{
    public static void Attach(ListBox list)
    {
        list.PropertyChanged += (_, e) =>
        {
            if (e.Property != ItemsControl.ItemsSourceProperty) return;
            if (e.NewValue is INotifyCollectionChanged ncc)
                ncc.CollectionChanged += (_, ce) =>
                {
                    if (ce.Action != NotifyCollectionChangedAction.Add) return;
                    Dispatcher.UIThread.Post(() =>
                    {
                        int n = list.ItemCount;
                        if (n > 0) list.ScrollIntoView(n - 1);
                    }, DispatcherPriority.Background);
                };
        };
    }
}
