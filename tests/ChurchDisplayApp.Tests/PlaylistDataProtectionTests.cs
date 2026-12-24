using System.IO;
using ChurchDisplayApp.Models;
using ChurchDisplayApp.Services;
using Xunit;

namespace ChurchDisplayApp.Tests;

/// <summary>
/// Phase 3 (tasks 10, 11, 13, 14). Every file lives in a throwaway temp folder; nothing touches the real
/// recovery file or any playlist the operator uses.
/// </summary>
public sealed class PlaylistDataProtectionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cda-p3-" + Guid.NewGuid().ToString("N"));

    public PlaylistDataProtectionTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string Media(string name)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, new byte[] { 0 });
        return path;
    }

    private static string Json(string s) => System.Text.Json.JsonSerializer.Serialize(s);
    private static string V2(params string[] paths) =>
        "{\"version\":2,\"items\":[" + string.Join(",", paths.Select(p => $"{{\"fullPath\":{Json(p)},\"volume\":0.5}}")) + "]}";

    private string RecoveryPath => Path.Combine(_dir, "recovery.cdplaylist");

    private PlaylistManager ManagerWithRecovery(string? primary, string? backup)
    {
        if (primary != null) File.WriteAllText(RecoveryPath, primary);
        if (backup != null) File.WriteAllText(RecoveryPath + ".bak", backup);
        var pm = new PlaylistManager { RecoveryPath = RecoveryPath };
        pm.HoldExistingRecovery();
        return pm;
    }

    private string[] PreservedFiles(string pattern) => Directory.GetFiles(_dir, pattern);

    // ── Task 10: crash recovery on launch ────────────────────────────────────

    [Fact]
    public void Unresolved_recovery_survives_autosave_load_save_and_clear()
    {
        var recovered = V2(Media("old.mp3"));
        var pm = ManagerWithRecovery(recovered, null);
        Assert.True(pm.RecoveryUnresolved);

        // A playlist opened from File Explorer, edited, autosaved, saved and cleared.
        var shellFile = Path.Combine(_dir, "sunday.cdplaylist");
        File.WriteAllText(shellFile, V2(Media("new.mp3")));
        pm.LoadPlaylist(shellFile);
        pm.Items.Add(new PlaylistItem(Media("extra.mp3")));
        pm.SaveRecovery();
        pm.SavePlaylist(shellFile);
        pm.Clear();
        pm.DeleteRecovery(); // what closing the app does

        Assert.Equal(recovered, File.ReadAllText(RecoveryPath));
    }

    [Fact]
    public void Accepting_recovery_restores_it_as_unsaved_and_resumes_autosave()
    {
        var song = Media("song.mp3");
        var pm = ManagerWithRecovery(V2(song), null);

        var result = pm.TryRestoreRecovery();

        Assert.Equal(RecoveryRestoreStatus.Restored, result.Status);
        Assert.Single(pm.Items);
        Assert.True(pm.IsDirty);
        Assert.Null(pm.CurrentFilePath);
        Assert.False(pm.RecoveryUnresolved);

        pm.Items.Add(new PlaylistItem(Media("two.mp3")));
        pm.SaveRecovery();
        Assert.Contains("two.mp3", File.ReadAllText(RecoveryPath));
    }

    [Fact]
    public void Declining_recovery_keeps_one_copy_and_releases_the_hold()
    {
        var recovered = V2(Media("old.mp3"));
        var pm = ManagerWithRecovery(recovered, null);

        var kept = pm.DeclineRecovery();

        Assert.NotNull(kept);
        Assert.Equal(recovered, File.ReadAllText(kept!));
        Assert.False(File.Exists(RecoveryPath));
        Assert.False(pm.RecoveryUnresolved);
        Assert.Empty(pm.Items);
    }

    [Fact]
    public void Nothing_held_when_there_was_no_crash()
    {
        var pm = ManagerWithRecovery(null, null);
        Assert.False(pm.RecoveryUnresolved);
        pm.Items.Add(new PlaylistItem(Media("a.mp3")));
        pm.SaveRecovery();
        Assert.True(File.Exists(RecoveryPath));
    }

    // ── Task 13: damaged recovery data ───────────────────────────────────────

    [Fact]
    public void Damaged_primary_with_good_backup_restores_the_backup_and_keeps_the_damaged_copy()
    {
        var pm = ManagerWithRecovery("{ not json", V2(Media("song.mp3")));

        var result = pm.TryRestoreRecovery();

        Assert.Equal(RecoveryRestoreStatus.RestoredFromBackup, result.Status);
        Assert.Single(pm.Items);
        var copy = Assert.Single(result.PreservedCopies);
        Assert.Equal("{ not json", File.ReadAllText(copy));
        Assert.Contains("-damaged-", Path.GetFileName(copy));
    }

    [Fact]
    public void Both_copies_damaged_are_kept_under_unique_names_before_anything_is_removed()
    {
        var pm = ManagerWithRecovery("{ broken primary", "[ broken backup");

        var result = pm.TryRestoreRecovery();

        Assert.Equal(RecoveryRestoreStatus.Damaged, result.Status);
        Assert.Equal(2, result.PreservedCopies.Count);
        Assert.Equal(2, result.PreservedCopies.Distinct().Count());
        Assert.Contains(result.PreservedCopies, c => File.ReadAllText(c) == "{ broken primary");
        Assert.Contains(result.PreservedCopies, c => File.ReadAllText(c) == "[ broken backup");
        Assert.Empty(pm.Items);
        Assert.False(pm.RecoveryUnresolved);
    }

    [Fact]
    public void Repeated_damage_never_overwrites_an_earlier_preserved_copy()
    {
        ManagerWithRecovery("{ first", null).TryRestoreRecovery();
        ManagerWithRecovery("{ second", null).TryRestoreRecovery();

        var copies = PreservedFiles("recovery-damaged-*.cdplaylist");
        Assert.Equal(2, copies.Length);
        Assert.Contains(copies, c => File.ReadAllText(c) == "{ first");
        Assert.Contains(copies, c => File.ReadAllText(c) == "{ second");
    }

    [Fact]
    public void Temporary_read_failure_leaves_every_file_in_place_and_keeps_it_protected()
    {
        var primary = V2(Media("new.mp3"));
        var backup = V2(Media("older.mp3"));
        var pm = ManagerWithRecovery(primary, backup);

        RecoveryRestoreResult result;
        using (new FileStream(RecoveryPath, FileMode.Open, FileAccess.Read, FileShare.None))
            result = pm.TryRestoreRecovery();

        Assert.Equal(RecoveryRestoreStatus.Unreadable, result.Status);
        Assert.Empty(pm.Items); // the older backup was not restored over the newer copy
        Assert.True(pm.RecoveryUnresolved);
        Assert.Equal(primary, File.ReadAllText(RecoveryPath));
        Assert.Equal(backup, File.ReadAllText(RecoveryPath + ".bak"));

        // New work this session must not overwrite it either.
        pm.Items.Add(new PlaylistItem(Media("other.mp3")));
        pm.SaveRecovery();
        Assert.Equal(primary, File.ReadAllText(RecoveryPath));

        // Next launch: readable again and restored.
        var next = ManagerWithRecovery(null, null);
        Assert.True(next.RecoveryUnresolved);
        Assert.Equal(RecoveryRestoreStatus.Restored, next.TryRestoreRecovery().Status);
    }

    [Fact]
    public void Only_a_backup_left_is_still_offered_and_restored()
    {
        var pm = ManagerWithRecovery(null, V2(Media("song.mp3")));
        Assert.True(pm.RecoveryUnresolved);
        Assert.Equal(RecoveryRestoreStatus.RestoredFromBackup, pm.TryRestoreRecovery().Status);
    }

    // ── Task 11: Clear List never lets Save overwrite the original ───────────

    [Fact]
    public void Clear_on_an_emptied_saved_playlist_forgets_the_file_so_save_cannot_overwrite_it()
    {
        var original = Path.Combine(_dir, "service.cdplaylist");
        var pm = new PlaylistManager();
        pm.Items.Add(new PlaylistItem(Media("a.mp3")));
        pm.Items.Add(new PlaylistItem(Media("b.mp3")));
        pm.SavePlaylist(original);
        var bytes = File.ReadAllBytes(original);

        // Remove every item, then Clear List.
        while (pm.Items.Count > 0) pm.RemoveAt(0);
        Assert.Equal(original, pm.CurrentFilePath); // still tied to the file until Clear
        pm.Clear();
        pm.Items.Add(new PlaylistItem(Media("different.mp4")));

        Assert.Null(pm.CurrentFilePath); // Save will ask for a new destination
        Assert.Equal("Untitled playlist", pm.DisplayName);
        Assert.Equal(bytes, File.ReadAllBytes(original));
    }

    [Fact]
    public void Ordinary_edits_stay_with_the_original_file()
    {
        var original = Path.Combine(_dir, "service.cdplaylist");
        var pm = new PlaylistManager();
        pm.Items.Add(new PlaylistItem(Media("a.mp3")));
        pm.SavePlaylist(original);

        pm.Items.Add(new PlaylistItem(Media("b.mp3")));
        pm.RemoveAt(0);

        Assert.Equal(original, pm.CurrentFilePath);
        Assert.True(pm.IsDirty);
    }

    // ── Task 14: empty playlist state, both formats ──────────────────────────

    [Theory]
    [InlineData(".cdplaylist", false)]
    [InlineData(".pls", false)]
    [InlineData(".pls", true)] // legacy content: an array of paths
    public void Emptying_a_saved_playlist_keeps_its_name_and_shows_the_edit(string ext, bool legacyContent)
    {
        var a = Media("a.mp3");
        var file = Path.Combine(_dir, "list" + ext);
        File.WriteAllText(file, legacyContent ? $"[{Json(a)}]" : V2(a));
        var pm = new PlaylistManager();
        pm.LoadPlaylist(file);
        Assert.False(pm.IsDirty);

        var item = pm.Items[0];
        pm.RemoveAt(0);

        Assert.True(pm.IsDirty);
        Assert.True(pm.IsEditedEmptyPlaylist);
        Assert.Equal("list", pm.DisplayName);

        pm.Items.Insert(0, item); // undo
        Assert.Single(pm.Items);
        Assert.True(pm.IsDirty);
        Assert.False(pm.IsEditedEmptyPlaylist);
        Assert.Equal(file, pm.CurrentFilePath);
    }

    [Fact]
    public void Emptying_an_untitled_playlist_is_the_same_as_a_new_one()
    {
        var pm = new PlaylistManager();
        var item = new PlaylistItem(Media("a.mp3"));
        pm.Items.Add(item);
        Assert.Equal("Untitled playlist", pm.DisplayName);

        pm.RemoveItem(item);

        Assert.False(pm.IsDirty);
        Assert.Null(pm.DisplayName);
        Assert.False(pm.IsEditedEmptyPlaylist);

        pm.Items.Add(item); // undo
        Assert.True(pm.IsDirty);
        Assert.Equal("Untitled playlist", pm.DisplayName);
    }

    [Fact]
    public void Emptying_the_list_drops_this_sessions_stale_recovery_snapshot()
    {
        var pm = new PlaylistManager { RecoveryPath = RecoveryPath };
        var item = new PlaylistItem(Media("a.mp3"));
        pm.Items.Add(item);
        pm.SaveRecovery();
        Assert.True(File.Exists(RecoveryPath));

        pm.RemoveItem(item);

        Assert.False(File.Exists(RecoveryPath)); // a crash now must not bring back the removed item
    }

    [Fact]
    public void Clear_and_new_service_give_a_clean_untitled_state()
    {
        var file = Path.Combine(_dir, "list.cdplaylist");
        File.WriteAllText(file, V2(Media("a.mp3")));
        var pm = new PlaylistManager();
        pm.LoadPlaylist(file);

        pm.Clear();
        Assert.False(pm.IsDirty);
        Assert.Null(pm.CurrentFilePath);
        Assert.Null(pm.DisplayName);

        // "Make service" adds to the cleared list: a new, unsaved playlist.
        pm.Items.Add(new PlaylistItem(Media("call.mp4")));
        Assert.True(pm.IsDirty);
        Assert.Equal("Untitled playlist", pm.DisplayName);
    }
}

/// <summary>Phase 3 task 12: remembered service files survive an offline drive.</summary>
public class ServiceSlotFilesTests
{
    private static ServiceSlot Slot(string? path, bool sticky) => new() { FilePath = path, IsSticky = sticky, DisplayName = "Slot" };

    [Fact]
    public void Remembered_file_on_an_offline_drive_is_kept_and_marked_unavailable()
    {
        var slot = Slot(@"E:\Worship\prelude.mp4", sticky: true);

        var changed = ServiceSlotFiles.ForgetUnrememberedFiles(new[] { slot });

        Assert.False(changed);
        Assert.Equal(@"E:\Worship\prelude.mp4", slot.FilePath);
        Assert.Equal(SlotFileState.Unavailable, ServiceSlotFiles.GetState(slot, _ => false));
    }

    [Fact]
    public void Reconnecting_the_drive_makes_it_available_again()
    {
        var slot = Slot(@"E:\Worship\prelude.mp4", sticky: true);
        var driveOnline = false;
        Func<string, bool> exists = _ => driveOnline;

        Assert.Equal(SlotFileState.Unavailable, ServiceSlotFiles.GetState(slot, exists));
        ServiceSlotFiles.ForgetUnrememberedFiles(new[] { slot }); // app restarted while still offline
        driveOnline = true;
        Assert.Equal(SlotFileState.Available, ServiceSlotFiles.GetState(slot, exists));
    }

    [Fact]
    public void Slots_without_remember_start_empty()
    {
        var slot = Slot(@"C:\media\once.mp3", sticky: false);
        Assert.True(ServiceSlotFiles.ForgetUnrememberedFiles(new[] { slot }));
        Assert.Null(slot.FilePath);
        Assert.Equal(SlotFileState.NoFile, ServiceSlotFiles.GetState(slot, _ => true));
    }

    [Fact]
    public void A_failing_existence_check_counts_as_unavailable_not_forgotten()
    {
        var slot = Slot(@"\\server\share\a.mp4", sticky: true);
        Assert.Equal(SlotFileState.Unavailable, ServiceSlotFiles.GetState(slot, _ => throw new IOException("network")));
        Assert.NotNull(slot.FilePath);
    }
}
