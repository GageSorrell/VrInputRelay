using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using VrInputRelay.Core.ViewModels;

namespace VrInputRelay.App;

/// <summary>Functions used by <c>x:Bind</c> in XAML.</summary>
public static class Converters
{
    /// <summary>Maps a notice severity to the InfoBar's severity.</summary>
    public static InfoBarSeverity Severity(NoticeSeverity severity) => severity switch
    {
        NoticeSeverity.Success => InfoBarSeverity.Success,
        NoticeSeverity.Warning => InfoBarSeverity.Warning,
        NoticeSeverity.Error => InfoBarSeverity.Error,
        _ => InfoBarSeverity.Informational
    };

    /// <summary>Visible when the list has items.</summary>
    public static Visibility VisibleWhenAny(IReadOnlyList<string> items) => items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The device list's placeholder.</summary>
    public static string DevicePlaceholder(bool hasDevices) => hasDevices ? "Choose a headset" : "No paired headsets";

    /// <summary>Numbers steps for display.</summary>
    public static IReadOnlyList<string> Numbered(IReadOnlyList<string> steps) =>
        steps.Select((step, index) => $"{index + 1}. {step}").ToList();
}

/// <summary>Posts view-model work to the WinUI thread.</summary>
internal sealed class DispatcherQueueDispatcher(Microsoft.UI.Dispatching.DispatcherQueue queue) : IUiDispatcher
{
    public void Post(Action action) => queue.TryEnqueue(() => action());
}
