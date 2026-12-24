namespace ChurchDisplayApp.Services;

/// <summary>
/// A playlist file finished opening after the operator had already changed the current playlist. The current
/// playlist was left exactly as it is; the caller asks the operator what to do.
/// </summary>
public sealed class PlaylistChangedDuringLoadException : InvalidOperationException
{
    public PlaylistChangedDuringLoadException(string filePath)
        : base($"The playlist was changed while '{System.IO.Path.GetFileName(filePath)}' was opening, so it was not replaced.")
    {
        FilePath = filePath;
    }

    /// <summary>The file that was being opened.</summary>
    public string FilePath { get; }
}
