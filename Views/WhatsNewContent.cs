using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using FitsCalibrator.Services;

namespace FitsCalibrator.Views;

/// <summary>
/// Builds the body of the "What's New" popup: the version's highlights first and emphasized
/// (semibold, gold bullet), then the other brief items, then a pointer to Help → Revision History.
/// Falls back to the version's Rev History bullets when WhatsNewData has no entry for it.
/// Same design as TransitLab 3.0.0's WhatsNewContent, in this app's shared text styles.
/// Public so the screenshot harness can render it.
/// </summary>
public static class WhatsNewContent
{
    public static Control? Build(string version)
    {
        var panel = new StackPanel { Spacing = 6 };
        var wn = WhatsNewData.For(version);
        if (wn is not null)
        {
            panel.Children.Add(Heading("Highlights"));
            foreach (var h in wn.Highlights)
                panel.Children.Add(Item(h, emphasized: true));
            if (wn.Other.Length > 0)
            {
                var also = Heading("Also in this version");
                also.Margin = new Thickness(0, 10, 0, 0);
                panel.Children.Add(also);
                foreach (var o in wn.Other)
                    panel.Children.Add(Item(o, emphasized: false));
            }
        }
        else
        {
            var entry = RevisionHistoryData.All.FirstOrDefault(e => e.Version == version);
            if (entry is null) return null;
            foreach (var b in entry.Bullets)
                panel.Children.Add(new TextBlock { Text = b, TextWrapping = TextWrapping.Wrap });
        }
        panel.Children.Add(new TextBlock
        {
            Text = "Details: Help → Revision History.",
            TextWrapping = TextWrapping.Wrap,
            Classes = { "hint" },
            Margin = new Thickness(0, 10, 0, 0),
        });
        return panel;
    }

    private static TextBlock Heading(string text) => new() { Text = text, Classes = { "h2" } };

    private static Control Item(string text, bool emphasized)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var dot = new TextBlock { Text = "•", Margin = new Thickness(2, 0, 8, 0) };
        if (emphasized && Application.Current?.FindResource("BrushWarn") is IBrush gold)
            dot.Foreground = gold;
        var tb = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontWeight = emphasized ? FontWeight.SemiBold : FontWeight.Normal,
        };
        Grid.SetColumn(tb, 1);
        grid.Children.Add(dot);
        grid.Children.Add(tb);
        return grid;
    }
}
