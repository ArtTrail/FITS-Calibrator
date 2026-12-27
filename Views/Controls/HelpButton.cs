using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using System;

namespace FitsCalibrator.Views.Controls;

/// <summary>
/// A small "[?]" button placed beside a section header (the TransitLab convention). Clicking it
/// opens a scrollable explanation of that section, with the OK button always reachable. Set
/// <see cref="HelpTitle"/> and <see cref="HelpText"/> in XAML (use "&amp;#10;" for line breaks).
/// </summary>
public class HelpButton : Button
{
    public static readonly StyledProperty<string> HelpTitleProperty =
        AvaloniaProperty.Register<HelpButton, string>(nameof(HelpTitle), "Help");
    public static readonly StyledProperty<string> HelpTextProperty =
        AvaloniaProperty.Register<HelpButton, string>(nameof(HelpText), "");

    public string HelpTitle { get => GetValue(HelpTitleProperty); set => SetValue(HelpTitleProperty, value); }
    public string HelpText  { get => GetValue(HelpTextProperty);  set => SetValue(HelpTextProperty, value); }

    // Render with the normal Button template/styles.
    protected override Type StyleKeyOverride => typeof(Button);

    public HelpButton()
    {
        Content = "[?]";
        FontSize = 11;
        Padding = new Thickness(4, 0);
        MinWidth = 0;
        VerticalAlignment = VerticalAlignment.Center;
        ToolTip.SetTip(this, "Explain this section");
    }

    protected override async void OnClick()
    {
        base.OnClick();
        var owner = TopLevel.GetTopLevel(this) as Window;
        var ok = new Button { Content = "OK", MinWidth = 80, IsDefault = true, IsCancel = true };
        ok.Classes.Add("primary");
        var text = new SelectableTextBlock
        {
            Text = HelpText, TextWrapping = TextWrapping.Wrap,
        };
        var dlg = new Window
        {
            Title = HelpTitle,
            Width = 620, MaxHeight = 640, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            CanResize = true,
            MinWidth = 360,
            // #33 layout: OK at the bottom right under a separator, so a long explanation never pushes it off-screen.
            Content = FitsCalibrator.MainWindow.DialogLayout(text, ok),
        };
        ok.Click += (_, _) => dlg.Close();
        if (owner is not null) await dlg.ShowDialog(owner); else dlg.Show();
    }
}
