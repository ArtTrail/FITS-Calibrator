using Avalonia.Controls;

namespace FitsCalibrator.Views.Tabs;

public partial class MasterFramesView : UserControl
{
    public MasterFramesView()
    {
        InitializeComponent();
        AutoScroll.Attach(LogList);
    }
}
