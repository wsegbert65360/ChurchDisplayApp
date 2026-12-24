using ChurchDisplayApp.Models;

namespace ChurchDisplayApp.Services;

/// <summary>Whether a service slot's file can be used right now.</summary>
public enum SlotFileState
{
    /// <summary>No file assigned.</summary>
    NoFile,
    /// <summary>The file is there and can be added.</summary>
    Available,
    /// <summary>A file is remembered but cannot be reached now (drive disconnected, file moved). Kept.</summary>
    Unavailable
}

/// <summary>
/// Rules for the files assigned to service slots. A remembered file is only ever forgotten by the operator
/// (Clear or unticking Remember); a drive that is offline today just makes it unavailable until it returns.
/// </summary>
public static class ServiceSlotFiles
{
    public static SlotFileState GetState(ServiceSlot slot, Func<string, bool> fileExists)
    {
        if (string.IsNullOrEmpty(slot.FilePath))
            return SlotFileState.NoFile;
        try
        {
            return fileExists(slot.FilePath) ? SlotFileState.Available : SlotFileState.Unavailable;
        }
        catch (Exception)
        {
            return SlotFileState.Unavailable;
        }
    }

    /// <summary>
    /// Called when the service builder opens: slots without Remember start empty. Remembered paths are kept
    /// whether or not their file can be reached. Returns true if anything changed.
    /// </summary>
    public static bool ForgetUnrememberedFiles(IEnumerable<ServiceSlot> slots)
    {
        var changed = false;
        foreach (var slot in slots)
        {
            if (!slot.IsSticky && !string.IsNullOrEmpty(slot.FilePath))
            {
                slot.FilePath = null;
                changed = true;
            }
        }
        return changed;
    }
}
