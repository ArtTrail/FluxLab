using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace SimpleFitsViewer.Views;

/// <summary>Help → Support: the support email address and a pointer to Submit Feedback.</summary>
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
        await cb.SetTextAsync(SupportEmail);
        CopiedText.IsVisible = true;
        await Task.Delay(2000);
        Dispatcher.UIThread.Post(() => CopiedText.IsVisible = false);
    }
}
