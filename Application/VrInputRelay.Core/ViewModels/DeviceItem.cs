using CommunityToolkit.Mvvm.ComponentModel;

namespace VrInputRelay.Core.ViewModels;

/// <summary>A headset in the device list.</summary>
public sealed partial class DeviceItem : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReady), nameof(StatusLabel))]
    private string readiness;

    [ObservableProperty]
    private string name;

    /// <summary>Creates an item from a device.</summary>
    public DeviceItem(DeviceInfo device)
    {
        Id = device.Id;
        name = device.Name;
        readiness = device.Readiness;
    }

    /// <summary>The Windows device id.</summary>
    public string Id { get; }

    /// <summary>Whether the headset can receive input now.</summary>
    public bool IsReady => Readiness == "ready";

    /// <summary>A short readiness label.</summary>
    public string StatusLabel => Guidance.ReadinessLabel(Readiness);

    /// <summary>Copies changed fields from a newer report.</summary>
    public void Update(DeviceInfo device)
    {
        Name = device.Name;
        Readiness = device.Readiness;
    }

    /// <summary>Whether this item is the device with the given id.</summary>
    public bool Is(string? id) => id is not null && string.Equals(Id, id, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public override string ToString() => Name;
}
