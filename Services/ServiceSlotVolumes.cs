using ChurchDisplayApp.Models;

namespace ChurchDisplayApp.Services;

/// <summary>
/// Per-slot volume rules. A slot either inherits the service default (stored as a negative value) or has its
/// own override. Showing an inherited value on a slider must never turn it into an override.
/// </summary>
public static class ServiceSlotVolumes
{
    public static bool IsInherited(ServiceSlot slot) => slot.DefaultVolume < 0;

    /// <summary>The volume a slot plays at: its override, or the current default.</summary>
    public static double Effective(ServiceSlot slot, double serviceDefault) =>
        IsInherited(slot) ? Math.Clamp(serviceDefault, 0.0, 1.0) : Math.Clamp(slot.DefaultVolume, 0.0, 1.0);

    /// <summary>The operator moved this slot's slider: from now on it has its own volume.</summary>
    public static void SetOverride(ServiceSlot slot, double volume) =>
        slot.DefaultVolume = Math.Clamp(volume, 0.0, 1.0);

    /// <summary>"Use default volume": the slot follows the default again.</summary>
    public static void ResetToDefault(ServiceSlot slot) => slot.DefaultVolume = -1.0;
}
