using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChurchDisplayApp.Models;

namespace ChurchDisplayApp.Services;

/// <summary>
/// Manages playlist operations including add, remove, save, and load functionality.
/// Tracks unsaved changes so the UI can prompt before closing or discarding.
/// </summary>
public class PlaylistManager
{
    private const int CurrentPlaylistVersion = 2;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>Gets the items in the playlist, in play order.</summary>
    public ObservableCollection<PlaylistItem> Items { get; } = new();

    /// <summary>
    /// Gets or sets the file used for crash-recovery snapshots. When null, recovery snapshots are disabled.
    /// </summary>
    public string? RecoveryPath { get; set; }

    private bool _isDirty;
    /// <summary>
    /// Gets whether the playlist has unsaved changes since the last save/load.
    /// </summary>
    public bool IsDirty
    {
        get => _isDirty;
        private set
        {
            if (_isDirty != value)
            {
                _isDirty = value;
                IsDirtyChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <summary>
    /// Raised when the IsDirty state changes.
    /// </summary>
    public event EventHandler? IsDirtyChanged;

    private string? _currentFilePath;
    /// <summary>
    /// Gets the file the playlist was last loaded from or saved to, or null for an unsaved playlist.
    /// </summary>
    public string? CurrentFilePath
    {
        get => _currentFilePath;
        private set
        {
            if (_currentFilePath != value)
            {
                _currentFilePath = value;
                CurrentFilePathChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <summary>Raised when <see cref="CurrentFilePath"/> changes.</summary>
    public event EventHandler? CurrentFilePathChanged;

    /// <summary>
    /// Gets a short name for the playlist: the file name, "Untitled playlist" for unsaved content,
    /// or null when there is nothing to name.
    /// </summary>
    public string? DisplayName =>
        CurrentFilePath != null
            ? Path.GetFileNameWithoutExtension(CurrentFilePath)
            : (Items.Count > 0 || IsDirty ? "Untitled playlist" : null);

    /// <summary>
    /// Default volume for newly created playlist items.
    /// </summary>
    public const double DefaultItemVolume = 1.0;

    /// <summary>
    /// Creates an empty playlist manager.
    /// </summary>
    public PlaylistManager()
    {
        Items.CollectionChanged += Items_CollectionChanged;
    }

    /// <summary>
    /// Increases on every change to the list (add, remove, move, clear, load). The remote control uses it
    /// to notice that its copy of the list is out of date.
    /// </summary>
    public int Version { get; private set; }

    /// <summary>
    /// Increases on every change the operator could lose: list changes (like <see cref="Version"/>) and also
    /// per-item volume changes. A background open compares it to decide whether it may still replace the list.
    /// </summary>
    public long EditStamp { get; private set; }

    private void Items_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Version++;
        EditStamp++;

        if (e.OldItems != null)
        {
            foreach (var oldItem in e.OldItems.OfType<PlaylistItem>())
            {
                UnhookItem(oldItem);
            }
        }

        if (e.NewItems != null)
        {
            foreach (var newItem in e.NewItems.OfType<PlaylistItem>())
            {
                HookItem(newItem);
            }
        }

        // Any collection mutation (add/remove/reorder/replace) marks playlist dirty, with one exception: an
        // untitled playlist whose last item was removed is the same as a new, empty one (nothing to save).
        // A saved playlist emptied by the operator stays dirty and keeps its file name, so the edit shows.
        if (e.Action != NotifyCollectionChangedAction.Reset)
        {
            if (Items.Count == 0)
            {
                IsDirty = CurrentFilePath != null;
                DeleteRecovery(); // a snapshot of items the operator has since removed must not come back
            }
            else
            {
                IsDirty = true;
            }
        }
    }

    /// <summary>True for an empty playlist that came from a file and was emptied by the operator.</summary>
    public bool IsEditedEmptyPlaylist => Items.Count == 0 && CurrentFilePath != null;

    /// <summary>
    /// Before building a new service: if the list is a saved playlist the operator emptied item by item,
    /// forget that file (as Clear List does) so the new service is untitled and Save cannot overwrite it.
    /// </summary>
    /// <returns>True when the old file was forgotten.</returns>
    public bool StartNewIfEmptied()
    {
        if (!IsEditedEmptyPlaylist)
            return false;
        Clear();
        return true;
    }

    private void HookItem(PlaylistItem item)
    {
        item.PropertyChanged -= PlaylistItem_PropertyChanged;
        item.PropertyChanged += PlaylistItem_PropertyChanged;
    }

    private void UnhookItem(PlaylistItem item)
    {
        item.PropertyChanged -= PlaylistItem_PropertyChanged;
    }

    private void UnhookAllItems()
    {
        foreach (var item in Items)
        {
            UnhookItem(item);
        }
    }

    private void PlaylistItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlaylistItem.Volume))
        {
            EditStamp++;
            IsDirty = true;
        }
    }

    /// <summary>Adds files to the playlist using the default service volume.</summary>
    public FileCheckResult AddFiles(string[] filePaths) =>
        AddFiles(filePaths, AppSettings.Current.DefaultServiceVolume);

    /// <summary>
    /// Adds multiple files to the playlist with a specified default volume. Checks each file first (on the
    /// calling thread: use <see cref="CheckFilesAsync"/> + <see cref="AddCheckedFiles"/> from the UI).
    /// </summary>
    /// <returns>What was added and what was skipped, and why.</returns>
    public FileCheckResult AddFiles(string[] filePaths, double volume)
    {
        var check = CheckFiles(filePaths ?? Array.Empty<string>());
        AddCheckedFiles(check.Accepted, volume);
        return check;
    }

    /// <summary>
    /// The one validation used by the file dialog, drag-and-drop and the service builder. Touches the disk
    /// but not the playlist, so it is safe to run on a background thread.
    /// </summary>
    public static FileCheckResult CheckFiles(IEnumerable<string> filePaths)
    {
        var accepted = new List<string>();
        var skipped = new List<SkippedFile>();
        foreach (var path in filePaths)
        {
            var reason = WhyUnusable(path);
            if (reason == null)
                accepted.Add(path);
            else
                skipped.Add(new SkippedFile(path, reason));
        }
        return new FileCheckResult(accepted, skipped);
    }

    /// <summary><see cref="CheckFiles"/> off the UI thread, so a slow or offline drive cannot freeze the controls.</summary>
    public static Task<FileCheckResult> CheckFilesAsync(IEnumerable<string> filePaths, CancellationToken cancellationToken = default)
    {
        var list = filePaths.ToList();
        return Task.Run(() => CheckFiles(list), cancellationToken);
    }

    /// <summary>Adds files already accepted by <see cref="CheckFiles"/>. Call on the UI thread.</summary>
    /// <param name="insertAt">Position to insert at (clamped), or null to append.</param>
    /// <returns>The number of items added.</returns>
    public int AddCheckedFiles(IEnumerable<string> accepted, double volume, int? insertAt = null)
    {
        var index = insertAt is int i ? Math.Clamp(i, 0, Items.Count) : Items.Count;
        var added = 0;
        foreach (var path in accepted)
        {
            Items.Insert(index++, new PlaylistItem(path, volume));
            added++;
        }
        return added;
    }

    /// <summary>Null when the file can be added, otherwise a short reason for the operator.</summary>
    private static string? WhyUnusable(string? filePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return "no file name";
            if (Directory.Exists(filePath))
                return "a folder, not a file";
            if (!MediaConstants.IsSupported(filePath))
                return "not a supported picture, video or audio type";
            if (!FileProbe.Exists(filePath))
                return "not found (drive disconnected?)";
            return null;
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "File validation failed for {Path}", filePath);
            return "could not be checked";
        }
    }

    /// <summary>Operator message for an add: counts only what was really added, and says why anything was skipped.</summary>
    public static string DescribeAdd(int added, IReadOnlyList<SkippedFile> skipped)
    {
        var addedText = added == 1 ? "Added 1 item." : $"Added {added} items.";
        if (skipped.Count == 0)
            return addedText;

        const int shown = 3;
        var details = string.Join("; ", skipped.Take(shown).Select(s => $"{Path.GetFileName(s.Path)}: {s.Reason}"));
        var more = skipped.Count > shown ? $"; and {skipped.Count - shown} more" : "";
        var skippedText = skipped.Count == 1 ? "Skipped 1 file" : $"Skipped {skipped.Count} files";
        return added == 0
            ? $"Nothing was added. {skippedText} ({details}{more})."
            : $"{addedText} {skippedText} ({details}{more}).";
    }

    /// <summary>
    /// Removes an item from the playlist.
    /// </summary>
    public void RemoveItem(PlaylistItem item)
    {
        if (item != null)
        {
            Items.Remove(item);
        }
    }

    /// <summary>
    /// Removes the item at the specified index.
    /// </summary>
    public void RemoveAt(int index)
    {
        if (index >= 0 && index < Items.Count)
        {
            Items.RemoveAt(index);
        }
    }

    /// <summary>
    /// Clears all items from the playlist, forgets the current file, and resets the dirty flag.
    /// </summary>
    public void Clear()
    {
        UnhookAllItems();
        Items.Clear();
        CurrentFilePath = null;
        IsDirty = false;
        DeleteRecovery();
    }

    /// <summary>
    /// Validates that a file exists and is a supported media format.
    /// </summary>
    public bool ValidateFile(string filePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return false;

            if (!FileProbe.Exists(filePath))
                return false;

            return MediaConstants.IsSupported(filePath);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "File validation failed");
            return false;
        }
    }

    /// <summary>
    /// Re-checks every item against the disk (off the UI thread) and updates <see cref="PlaylistItem.IsMissing"/>,
    /// so a drive that was plugged in or removed since the last check shows correctly. Call from the UI thread.
    /// </summary>
    public async Task RefreshMissingAsync()
    {
        var snapshot = Items.ToList();
        if (snapshot.Count == 0)
            return;

        try
        {
            var missing = await Task.Run(() => snapshot.Select(i => !File.Exists(i.FullPath)).ToArray());
            for (int i = 0; i < snapshot.Count; i++)
            {
                snapshot[i].IsMissing = missing[i];
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Could not refresh missing-file state");
        }
    }

    /// <summary>
    /// Saves the current playlist to a JSON file (written atomically, with a .bak of the previous version)
    /// and makes it the current file.
    /// New format: { "version": 2, "items": [{ "fullPath": "...", "relativePath": "...", "volume": 0.8 }] }
    /// </summary>
    public void SavePlaylist(string filePath)
    {
        try
        {
            var fullPath = Path.GetFullPath(filePath);
            WritePlaylistFile(fullPath, Path.GetDirectoryName(fullPath));
            CurrentFilePath = fullPath;
            IsDirty = false;
            DeleteRecovery();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to save playlist: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Writes a crash-recovery snapshot of the playlist to <see cref="RecoveryPath"/>.
    /// Does not change the dirty flag or the current file. Never throws. Does nothing while a recovery
    /// snapshot from an earlier session is still unresolved, so it can never be overwritten.
    /// </summary>
    public void SaveRecovery()
    {
        if (string.IsNullOrEmpty(RecoveryPath) || Items.Count == 0)
            return;

        if (RecoveryUnresolved)
        {
            Serilog.Log.Debug("Recovery snapshot skipped: the previous session's recovery file is not resolved yet");
            return;
        }

        try
        {
            WritePlaylistFile(RecoveryPath, relativeTo: null);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Could not write playlist recovery file");
        }
    }

    private string? RecoveryBackupPath => string.IsNullOrEmpty(RecoveryPath) ? null : RecoveryPath + ".bak";

    /// <summary>Gets whether a crash-recovery snapshot (or its backup copy) exists.</summary>
    public bool HasRecovery =>
        !string.IsNullOrEmpty(RecoveryPath) && (File.Exists(RecoveryPath) || File.Exists(RecoveryBackupPath));

    /// <summary>
    /// True while a recovery snapshot left by an earlier session has not been restored, declined or set aside.
    /// While true, nothing in this class writes, replaces or deletes the recovery files.
    /// </summary>
    public bool RecoveryUnresolved { get; private set; }

    /// <summary>
    /// Call once at startup, before autosave runs: protects any snapshot left by a crash until the operator
    /// has dealt with it.
    /// </summary>
    public void HoldExistingRecovery() => RecoveryUnresolved = HasRecovery;

    /// <summary>
    /// Deletes this session's crash-recovery snapshot, if any. Never throws. Never deletes an unresolved
    /// snapshot from an earlier session (use <see cref="DeclineRecovery"/> for that).
    /// </summary>
    public void DeleteRecovery()
    {
        if (string.IsNullOrEmpty(RecoveryPath) || RecoveryUnresolved)
            return;

        try
        {
            File.Delete(RecoveryPath);
            File.Delete(RecoveryBackupPath!);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Could not delete playlist recovery file");
        }
    }

    /// <summary>
    /// The operator chose not to restore the earlier session's playlist. The snapshot is moved to
    /// <see cref="DeclinedRecoveryPath"/> (replacing any previous declined copy) rather than deleted, in case
    /// the choice was a mistake. Never throws.
    /// </summary>
    /// <returns>The path of the kept copy, or null if none could be kept.</returns>
    public string? DeclineRecovery()
    {
        if (string.IsNullOrEmpty(RecoveryPath))
            return null;

        // Keep both copies: if the main file is damaged, the backup may be the only good one.
        var sources = new[] { (From: RecoveryPath, To: DeclinedRecoveryPath!), (From: RecoveryBackupPath!, To: DeclinedRecoveryBackupPath!) };
        string? kept = null;
        var allKept = true;
        foreach (var (from, to) in sources)
        {
            if (!File.Exists(from))
                continue;
            try
            {
                File.Copy(from, to, overwrite: true);
                kept ??= to;
            }
            catch (Exception ex)
            {
                allKept = false;
                Serilog.Log.Warning(ex, "Could not keep a copy of declined recovery file {Path}", from);
            }
        }

        RecoveryUnresolved = false;
        if (allKept)
            DeleteRecovery();
        else
            RecoveryUnresolved = true; // a copy could not be kept: never delete the last one
        return kept;
    }

    /// <summary>Where a declined recovery playlist is kept.</summary>
    public string? DeclinedRecoveryPath => string.IsNullOrEmpty(RecoveryPath)
        ? null
        : Path.Combine(Path.GetDirectoryName(RecoveryPath)!,
            Path.GetFileNameWithoutExtension(RecoveryPath) + "-declined" + Path.GetExtension(RecoveryPath));

    /// <summary>Where the backup of a declined recovery playlist is kept (it may be the only undamaged copy).</summary>
    public string? DeclinedRecoveryBackupPath => string.IsNullOrEmpty(RecoveryPath)
        ? null
        : Path.Combine(Path.GetDirectoryName(RecoveryPath)!,
            Path.GetFileNameWithoutExtension(RecoveryPath) + "-declined-backup" + Path.GetExtension(RecoveryPath));

    /// <summary>
    /// Restores the crash-recovery snapshot as an unsaved (dirty, untitled) playlist. Tries the snapshot, then
    /// its backup. A damaged copy is first preserved under a unique timestamped name, so nothing is lost.
    /// If a copy could not be read at all (for example the disk was busy), every file is left in place and
    /// the snapshot stays protected for the next launch. Never throws; the current list is kept on failure.
    /// </summary>
    public RecoveryRestoreResult TryRestoreRecovery()
    {
        if (string.IsNullOrEmpty(RecoveryPath))
            return new(RecoveryRestoreStatus.NotFound, Array.Empty<string>(), Array.Empty<string>(), null);

        var candidates = new[] { RecoveryPath, RecoveryBackupPath! }.Where(File.Exists).ToList();
        if (candidates.Count == 0)
        {
            RecoveryUnresolved = false;
            return new(RecoveryRestoreStatus.NotFound, Array.Empty<string>(), Array.Empty<string>(), null);
        }

        var preserved = new List<string>();
        var damaged = new List<string>();
        string? firstError = null;
        var unreadable = false;

        foreach (var path in candidates)
        {
            string json;
            try
            {
                json = File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Stop here rather than fall back to the (older) backup: once restored, autosave would later
                // replace this newer copy, which might be readable again after a restart.
                Serilog.Log.Warning(ex, "Recovery file {Path} could not be read", path);
                unreadable = true;
                firstError ??= ex.Message;
                break;
            }

            try
            {
                var problems = LoadFromText(json, path, fromRecovery: true);
                RecoveryUnresolved = false;
                var status = path == RecoveryPath
                    ? RecoveryRestoreStatus.Restored
                    : RecoveryRestoreStatus.RestoredFromBackup;
                return new(status, problems, preserved, firstError);
            }
            catch (InvalidOperationException ex)
            {
                Serilog.Log.Warning(ex, "Recovery file {Path} is damaged", path);
                firstError ??= ex.Message;
                damaged.Add(path);
                var copy = PreserveDamagedCopy(path);
                if (copy != null)
                    preserved.Add(copy);
            }
        }

        // Nothing could be restored. Every damaged copy has been preserved; a copy that could not even be
        // read is left exactly where it is.
        if (unreadable || preserved.Count < damaged.Count)
            return new(RecoveryRestoreStatus.Unreadable, Array.Empty<string>(), preserved, firstError);

        // All copies were damaged and are safely preserved elsewhere, so the originals can go.
        RecoveryUnresolved = false;
        DeleteRecovery();
        return new(RecoveryRestoreStatus.Damaged, Array.Empty<string>(), preserved, firstError);
    }

    /// <summary>Copies a damaged recovery file to a unique timestamped name next to it. Returns null on failure.</summary>
    private string? PreserveDamagedCopy(string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(RecoveryPath!)!;
            var baseName = Path.GetFileNameWithoutExtension(RecoveryPath!)
                + (path == RecoveryPath ? "-damaged-" : "-backup-damaged-")
                + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var ext = Path.GetExtension(RecoveryPath!);
            var target = Path.Combine(dir, baseName + ext);
            for (var n = 2; File.Exists(target); n++)
                target = Path.Combine(dir, $"{baseName}-{n}{ext}");

            File.Copy(path, target, overwrite: false);
            Serilog.Log.Information("Kept damaged recovery file {Path} as {Copy}", path, target);
            return target;
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Could not keep a copy of damaged recovery file {Path}", path);
            return null;
        }
    }

    private void WritePlaylistFile(string filePath, string? relativeTo)
    {
        var playlistData = new PlaylistDataV2
        {
            Version = CurrentPlaylistVersion,
            Items = Items.Select(item => new PlaylistItemData
            {
                FullPath = item.FullPath,
                RelativePath = GetRelativePath(relativeTo, item.FullPath),
                Volume = item.Volume
            }).ToList()
        };

        SafeFile.WriteAllTextAtomic(filePath, JsonSerializer.Serialize(playlistData, JsonOptions));
    }

    private static string? GetRelativePath(string? baseDirectory, string fullPath)
    {
        if (string.IsNullOrEmpty(baseDirectory))
            return null;

        try
        {
            var relative = Path.GetRelativePath(baseDirectory, fullPath);
            // Different drive: no relative path exists.
            return Path.IsPathRooted(relative) ? null : relative;
        }
        catch (ArgumentException ex)
        {
            Serilog.Log.Debug(ex, "No relative path for {Path}", fullPath);
            return null;
        }
    }

    /// <summary>
    /// Loads a playlist from a JSON file using a transaction approach.
    /// Supports both old format (array of path strings) and new format (array of objects with volume).
    /// Files that cannot be found are kept in the list, flagged as missing, so saving does not lose them.
    /// On error, the original playlist is preserved.
    /// </summary>
    /// <returns>Paths that were in the file but are missing or unusable.</returns>
    public IReadOnlyList<string> LoadPlaylist(string filePath) => LoadCore(filePath, fromRecovery: false);

    private IReadOnlyList<string> LoadCore(string filePath, bool fromRecovery) =>
        Apply(ReadAndParse(filePath, fromRecovery), filePath, fromRecovery);

    /// <summary>
    /// Opens a playlist without blocking the caller's thread: the disk read, the existence checks for every
    /// item and the parsing run in the background; only replacing the list happens on the calling (UI) thread.
    /// If <paramref name="cancellationToken"/> is cancelled first (a newer open superseded this one), the list
    /// is not touched. On any failure the current playlist is kept.
    /// </summary>
    /// <exception cref="OperationCanceledException">The load was superseded.</exception>
    /// <exception cref="PlaylistChangedDuringLoadException">
    /// The operator changed the playlist while the file was being read; nothing was replaced.
    /// </exception>
    /// <exception cref="InvalidOperationException">The file could not be read or used.</exception>
    public async Task<IReadOnlyList<string>> LoadPlaylistAsync(string filePath, CancellationToken cancellationToken = default)
    {
        // What the operator agreed to replace (they answered the save prompt for this list as it was then).
        var stampAtStart = EditStamp;
        var parsed = await Task.Run(() => ReadAndParse(filePath, fromRecovery: false), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        // Edits made while a slow file was opening (an item added, removed, moved or its volume changed) were
        // never covered by that prompt, so they must not be thrown away silently.
        if (EditStamp != stampAtStart)
            throw new PlaylistChangedDuringLoadException(filePath);

        return Apply(parsed, filePath, fromRecovery: false);
    }

    /// <summary>Reads and parses a playlist file. Does not touch the list; safe on any thread.</summary>
    private ParsedPlaylist ReadAndParse(string filePath, bool fromRecovery)
    {
        string json;
        try
        {
            if (!File.Exists(filePath))
                throw new FileNotFoundException("Playlist file not found", filePath);

            json = File.ReadAllText(filePath);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to load playlist: {ex.Message}", ex);
        }

        return ParseText(json, filePath, fromRecovery);
    }

    /// <summary>Parses <paramref name="json"/> and replaces the list only if it parses. Throws InvalidOperationException.</summary>
    private IReadOnlyList<string> LoadFromText(string json, string filePath, bool fromRecovery) =>
        Apply(ParseText(json, filePath, fromRecovery), filePath, fromRecovery);

    /// <summary>Parses without touching the list; safe on any thread. Throws InvalidOperationException.</summary>
    private ParsedPlaylist ParseText(string json, string filePath, bool fromRecovery)
    {
        try
        {
            var baseDirectory = fromRecovery ? null : Path.GetDirectoryName(Path.GetFullPath(filePath));
            var parsed = ParsePlaylist(json, baseDirectory);

            if (parsed.Items.Count == 0 && parsed.Invalid.Count > 0)
                throw new InvalidOperationException(
                    $"None of the {parsed.Invalid.Count} entries in this playlist could be used.");
            return parsed;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Failed to parse playlist: {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException($"Failed to load playlist: {ex.Message}", ex);
        }
    }

    /// <summary>Replaces the list with a parsed playlist. Call on the UI thread.</summary>
    private IReadOnlyList<string> Apply(ParsedPlaylist parsed, string filePath, bool fromRecovery)
    {
        try
        {
            UnhookAllItems();
            Items.Clear();

            foreach (var item in parsed.Items)
            {
                Items.Add(item);
            }

            CurrentFilePath = fromRecovery ? null : Path.GetFullPath(filePath);

            // Dirty when the list no longer matches the file: entries were dropped, paths were re-resolved,
            // or this is a recovered unsaved playlist.
            IsDirty = fromRecovery || parsed.Invalid.Count > 0 || parsed.PathsUpdated;

            if (!fromRecovery)
                DeleteRecovery();

            return parsed.Invalid
                .Concat(parsed.Items.Where(i => i.IsMissing).Select(i => i.FullPath))
                .ToList();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Failed to parse playlist: {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException($"Failed to load playlist: {ex.Message}", ex);
        }
    }

    private sealed class ParsedPlaylist
    {
        public List<PlaylistItem> Items { get; } = new();
        public List<string> Invalid { get; } = new();
        public bool PathsUpdated { get; set; }
    }

    /// <summary>
    /// Parses playlist JSON without modifying the collection.
    /// Returns the parsed items or throws an exception.
    /// </summary>
    private ParsedPlaylist ParsePlaylist(string json, string? baseDirectory)
    {
        var result = new ParsedPlaylist();

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in root.EnumerateArray())
            {
                AddEntry(entry, result, baseDirectory);
            }
        }
        else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("items", out var itemsArray))
        {
            if (root.TryGetProperty("version", out var versionProp)
                && versionProp.ValueKind == JsonValueKind.Number
                && versionProp.TryGetInt32(out var version)
                && version > CurrentPlaylistVersion)
            {
                throw new InvalidDataException(
                    "This playlist was saved by a newer version of the app. Please update the app to open it.");
            }

            if (itemsArray.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("Playlist items must be an array");
            }

            foreach (var entry in itemsArray.EnumerateArray())
            {
                AddEntry(entry, result, baseDirectory);
            }
        }
        else
        {
            throw new InvalidDataException("Unrecognized playlist format");
        }

        return result;
    }

    private static void AddEntry(JsonElement entry, ParsedPlaylist result, string? baseDirectory)
    {
        string? path = null;
        string? relative = null;
        double volume = DefaultItemVolume;

        if (entry.ValueKind == JsonValueKind.String)
        {
            path = entry.GetString();
        }
        else if (entry.ValueKind == JsonValueKind.Object)
        {
            if (entry.TryGetProperty("fullPath", out var fp) && fp.ValueKind == JsonValueKind.String)
                path = fp.GetString();

            if (entry.TryGetProperty("relativePath", out var rp) && rp.ValueKind == JsonValueKind.String)
                relative = rp.GetString();

            if (entry.TryGetProperty("volume", out var vp)
                && vp.ValueKind == JsonValueKind.Number
                && vp.TryGetDouble(out var parsedVolume)
                && double.IsFinite(parsedVolume))
            {
                volume = parsedVolume;
            }
        }

        if (string.IsNullOrWhiteSpace(path) && string.IsNullOrWhiteSpace(relative))
        {
            result.Invalid.Add("(empty path)");
            return;
        }

        // If the saved absolute path is gone (drive letter changed, folder moved together with the playlist),
        // try the path relative to the playlist file.
        var resolved = path;
        if ((string.IsNullOrWhiteSpace(resolved) || !File.Exists(resolved))
            && !string.IsNullOrWhiteSpace(relative) && baseDirectory != null)
        {
            try
            {
                var candidate = Path.GetFullPath(Path.Combine(baseDirectory, relative));
                if (File.Exists(candidate))
                {
                    resolved = candidate;
                    result.PathsUpdated = true;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                Serilog.Log.Debug(ex, "Relative path {Path} could not be resolved", relative);
            }
        }

        if (string.IsNullOrWhiteSpace(resolved) || !MediaConstants.IsSupported(resolved))
        {
            result.Invalid.Add(resolved ?? relative ?? "(empty path)");
            return;
        }

        result.Items.Add(new PlaylistItem(resolved, Math.Clamp(volume, 0.0, 1.0))
        {
            IsMissing = !File.Exists(resolved)
        });
    }

    /// <summary>
    /// Gets the item at the specified index, or null if index is invalid.
    /// </summary>
    public PlaylistItem? GetItem(int index)
    {
        if (index >= 0 && index < Items.Count)
            return Items[index];
        return null;
    }

    /// <summary>
    /// Playlist file format with per-item volume support.
    /// </summary>
    private class PlaylistDataV2
    {
        [JsonPropertyName("version")]
        public int Version { get; set; } = CurrentPlaylistVersion;

        [JsonPropertyName("items")]
        public List<PlaylistItemData> Items { get; set; } = new();
    }

    private class PlaylistItemData
    {
        [JsonPropertyName("fullPath")]
        public string FullPath { get; set; } = string.Empty;

        // Added after v2 shipped; older versions of the app ignore it.
        [JsonPropertyName("relativePath")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? RelativePath { get; set; }

        [JsonPropertyName("volume")]
        public double Volume { get; set; } = DefaultItemVolume;
    }
}
