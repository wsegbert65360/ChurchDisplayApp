namespace ChurchDisplayApp.Services;

/// <summary>What happened when the crash-recovery playlist was restored.</summary>
public enum RecoveryRestoreStatus
{
    /// <summary>The recovery file was restored.</summary>
    Restored,
    /// <summary>The recovery file was damaged (and kept aside); its backup copy was restored.</summary>
    RestoredFromBackup,
    /// <summary>Every copy was damaged. All were kept under timestamped names; nothing was restored.</summary>
    Damaged,
    /// <summary>A copy could not be read right now. Everything is left in place and offered again next launch.</summary>
    Unreadable,
    /// <summary>There was no recovery file.</summary>
    NotFound
}

/// <param name="Status">The outcome.</param>
/// <param name="Problems">Paths in the restored playlist that are missing or unusable.</param>
/// <param name="PreservedCopies">Damaged files that were copied aside, with their new paths.</param>
/// <param name="Error">The first error met, for the operator message and the log.</param>
public sealed record RecoveryRestoreResult(
    RecoveryRestoreStatus Status,
    IReadOnlyList<string> Problems,
    IReadOnlyList<string> PreservedCopies,
    string? Error)
{
    public bool Restored => Status is RecoveryRestoreStatus.Restored or RecoveryRestoreStatus.RestoredFromBackup;
}
