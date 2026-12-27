using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace FitsCalibrator.Views;

/// <summary>Help → Support: the support email and a way to Submit Feedback.</summary>
public partial class SupportView : UserControl
{
    public const string SupportEmail = "art.trail@icloud.com";

    public SupportView() => InitializeComponent();

    /// <summary>Set by the main window: opens Help → Submit Feedback.</summary>
    public Action? OpenFeedback { get; set; }

    private void OnFeedbackClick(object? sender, RoutedEventArgs e) => OpenFeedback?.Invoke();

    private async void OnCopyEmailClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } cb) return;
        bool ok = true;
        // Another program (a clipboard manager, Remote Desktop) can hold the clipboard: then
        // SetTextAsync throws, and in an async void handler that would close the app.
        try { await cb.SetTextAsync(SupportEmail); }
        catch (Exception) { ok = false; }
        CopiedText.Text = ok ? "✓ Copied" : "Couldn't copy: the clipboard is busy. Try again.";
        CopiedText.Classes.Set("ok", ok);
        CopiedText.IsVisible = true;
        await Task.Delay(2000);
        Dispatcher.UIThread.Post(() => CopiedText.IsVisible = false);
    }
}
