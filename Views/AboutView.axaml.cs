using Avalonia.Controls;

namespace FitsCalibrator.Views;

public partial class AboutView : UserControl
{
    public AboutView()
    {
        InitializeComponent();
        VersionText.Text = $"Version {AppVersion.Version}";
    }
}
