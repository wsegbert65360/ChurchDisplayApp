using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using ChurchDisplayApp.Models;
using ChurchDisplayApp.Services;
using Xunit;

namespace ChurchDisplayApp.Tests;

/// <summary>
/// The five issues from the review after Phase 7. Temp folders only; nothing touches real playlists or settings.
/// </summary>
public sealed class ReviewPlaylistTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cda-review-" + Guid.NewGuid().ToString("N"));

    public ReviewPlaylistTests() => Directory.CreateDirectory(_dir);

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

    private string Playlist(string name, params string[] paths)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, JsonSerializer.Serialize(paths));
        return path;
    }

    /// <summary>Runs <paramref name="body"/> on a UI-like thread, as the app does: continuations queue behind it.</summary>
    private static async Task OnUiThread(Func<Task> body)
    {
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                try { await body(); done.SetResult(); }
                catch (Exception ex) { done.SetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task;
    }

    // ── 1. A slow open must not overwrite changes made while it loads ───────────────────────────────────

    [Fact]
    public Task Item_added_while_a_playlist_opens_is_not_overwritten() => OnUiThread(async () =>
    {
        var pm = new PlaylistManager();
        var file = Playlist("slow.cdplaylist", Media("from-file.mp3"));

        var load = pm.LoadPlaylistAsync(file);                      // background read starts
        pm.Items.Add(new PlaylistItem(Media("added-meanwhile.mp3"))); // operator keeps working

        await Assert.ThrowsAsync<PlaylistChangedDuringLoadException>(() => load);
        Assert.Single(pm.Items);
        Assert.Equal("added-meanwhile.mp3", pm.Items[0].FileName);
        Assert.Null(pm.CurrentFilePath);
    });

    [Fact]
    public Task Volume_changed_while_a_playlist_opens_is_not_overwritten() => OnUiThread(async () =>
    {
        var pm = new PlaylistManager();
        pm.Items.Add(new PlaylistItem(Media("current.mp3"), 1.0));
        var file = Playlist("slow.cdplaylist", Media("from-file.mp3"));

        var load = pm.LoadPlaylistAsync(file);
        pm.Items[0].Volume = 0.4;

        await Assert.ThrowsAsync<PlaylistChangedDuringLoadException>(() => load);
        Assert.Equal(0.4, pm.Items[0].Volume, 3);
    });

    [Fact]
    public Task Without_changes_the_open_still_replaces_the_list() => OnUiThread(async () =>
    {
        var pm = new PlaylistManager();
        pm.Items.Add(new PlaylistItem(Media("old.mp3")));
        var file = Playlist("next.cdplaylist", Media("a.mp3"), Media("b.mp3"));

        await pm.LoadPlaylistAsync(file);

        Assert.Equal(2, pm.Items.Count);
        Assert.Equal(file, pm.CurrentFilePath);
    });

    // ── 2. A service built after emptying a saved playlist must not overwrite it ────────────────────────

    [Fact]
    public void Service_built_into_an_emptied_saved_playlist_becomes_a_new_untitled_playlist()
    {
        var original = Path.Combine(_dir, "sunday.cdplaylist");
        var pm = new PlaylistManager();
        pm.Items.Add(new PlaylistItem(Media("a.mp3")));
        pm.Items.Add(new PlaylistItem(Media("b.mp3")));
        pm.SavePlaylist(original);
        var bytes = File.ReadAllBytes(original);

        while (pm.Items.Count > 0) pm.RemoveAt(0);   // emptied item by item (no Clear List)
        Assert.True(pm.StartNewIfEmptied());         // what the service builder now does first
        pm.AddCheckedFiles(new[] { Media("call-to-worship.mp4") }, 1.0);

        Assert.Null(pm.CurrentFilePath);             // Save will ask for a new name
        Assert.Equal("Untitled playlist", pm.DisplayName);
        Assert.Equal(bytes, File.ReadAllBytes(original));
    }

    [Fact]
    public void A_playlist_with_items_or_without_a_file_is_left_alone()
    {
        var saved = Path.Combine(_dir, "keep.cdplaylist");
        var pm = new PlaylistManager();
        pm.Items.Add(new PlaylistItem(Media("a.mp3")));
        pm.SavePlaylist(saved);

        Assert.False(pm.StartNewIfEmptied());
        Assert.Equal(saved, pm.CurrentFilePath);
        Assert.False(new PlaylistManager().StartNewIfEmptied());
    }

    // ── 3. Declining recovery keeps a good backup when the main copy is damaged ─────────────────────────

    [Fact]
    public void Declining_with_a_damaged_main_copy_keeps_the_good_backup()
    {
        var recovery = Path.Combine(_dir, "recovery.cdplaylist");
        var goodBackup = JsonSerializer.Serialize(new[] { Media("song.mp3") });
        File.WriteAllText(recovery, "{ damaged");
        File.WriteAllText(recovery + ".bak", goodBackup);
        var pm = new PlaylistManager { RecoveryPath = recovery };
        pm.HoldExistingRecovery();

        pm.DeclineRecovery();

        Assert.Equal("{ damaged", File.ReadAllText(pm.DeclinedRecoveryPath!));
        Assert.Equal(goodBackup, File.ReadAllText(pm.DeclinedRecoveryBackupPath!));
        Assert.False(File.Exists(recovery));
        Assert.False(File.Exists(recovery + ".bak"));
        Assert.False(pm.RecoveryUnresolved);

        // The kept backup can still be opened as a playlist.
        var reopened = new PlaylistManager();
        reopened.LoadPlaylist(pm.DeclinedRecoveryBackupPath!);
        Assert.Single(reopened.Items);
    }

    [Fact]
    public void If_a_copy_cannot_be_kept_nothing_is_deleted()
    {
        var recovery = Path.Combine(_dir, "recovery.cdplaylist");
        File.WriteAllText(recovery, "[]");
        File.WriteAllText(recovery + ".bak", "[]");
        var pm = new PlaylistManager { RecoveryPath = recovery };
        pm.HoldExistingRecovery();

        // The place the backup copy would go is locked.
        File.WriteAllText(pm.DeclinedRecoveryBackupPath!, "old");
        using (new FileStream(pm.DeclinedRecoveryBackupPath!, FileMode.Open, FileAccess.Read, FileShare.None))
            pm.DeclineRecovery();

        Assert.True(File.Exists(recovery));
        Assert.True(File.Exists(recovery + ".bak"));
        Assert.True(pm.RecoveryUnresolved);
    }
}

/// <summary>4. The preview drops frames that may no longer match the output.</summary>
public class PreviewFrameResetTests
{
    private const string Video = @"C:\media\anthem.mp4";

    [Fact]
    public void Restarting_the_same_video_drops_the_old_frame() =>
        Assert.True(PreviewFrameReset.Needed(Video, 7, ProjectorStatus.Connected, Video, 8, ProjectorStatus.Connected));

    [Fact]
    public void Pause_and_resume_keep_the_paused_frame() =>
        Assert.False(PreviewFrameReset.Needed(Video, 7, ProjectorStatus.Connected, Video, 7, ProjectorStatus.Connected));

    [Fact]
    public void Hiding_or_losing_the_projector_drops_the_frame()
    {
        Assert.True(PreviewFrameReset.Needed(Video, 7, ProjectorStatus.Connected, Video, 7, ProjectorStatus.Hidden));
        Assert.True(PreviewFrameReset.Needed(Video, 7, ProjectorStatus.Connected, Video, 7, ProjectorStatus.Disconnected));
        Assert.True(PreviewFrameReset.Needed(Video, 7, ProjectorStatus.Blanked, Video, 7, ProjectorStatus.Error));
    }

    [Fact]
    public void Staying_hidden_does_not_keep_blanking_fresh_frames()
    {
        Assert.False(PreviewFrameReset.Needed(Video, 7, ProjectorStatus.Hidden, Video, 7, ProjectorStatus.Hidden));
        Assert.False(PreviewFrameReset.Needed(Video, 7, ProjectorStatus.Hidden, Video, 7, ProjectorStatus.Connected));
    }

    [Fact]
    public void Different_media_always_drops_the_frame() =>
        Assert.True(PreviewFrameReset.Needed(Video, 7, ProjectorStatus.Connected, @"C:\media\slide.png", null, ProjectorStatus.Connected));
}

[CollectionDefinition("FileProbe", DisableParallelization = true)]
public class FileProbeCollection { }

/// <summary>5. File checks cannot freeze the controls when a network drive is unavailable.</summary>
[Collection("FileProbe")]
public sealed class FileProbeTests : IDisposable
{
    private const string Offline = @"\\offline-server-cda-test\share\";
    private readonly Func<string, bool> _originalCheck = FileProbe.ExistsCheck;
    private readonly Func<DateTime> _originalClock = FileProbe.UtcNow;
    private int _slowCalls;
    private DateTime _now = new(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc);

    public FileProbeTests()
    {
        FileProbe.ClearUnreachable();
        FileProbe.UtcNow = () => _now;
        // Only the fake offline server is slow; every other path behaves normally.
        FileProbe.ExistsCheck = path =>
        {
            if (!path.StartsWith(Offline, StringComparison.OrdinalIgnoreCase))
                return File.Exists(path);
            Interlocked.Increment(ref _slowCalls);
            Thread.Sleep(5000);
            return true;
        };
    }

    public void Dispose()
    {
        FileProbe.ExistsCheck = _originalCheck;
        FileProbe.UtcNow = _originalClock;
        FileProbe.ClearUnreachable();
    }

    [Fact]
    public void An_unreachable_server_answers_within_the_time_limit()
    {
        var watch = Stopwatch.StartNew();
        var exists = FileProbe.Exists(Offline + "hymn.mp4", TimeSpan.FromMilliseconds(200));
        watch.Stop();

        Assert.False(exists);
        Assert.True(watch.ElapsedMilliseconds < 2000, $"took {watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Later_checks_on_the_same_server_answer_at_once_until_it_is_retried()
    {
        FileProbe.Exists(Offline + "a.mp4", TimeSpan.FromMilliseconds(200));
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 10; i++)
            Assert.False(FileProbe.Exists(Offline + $"item{i}.mp4", TimeSpan.FromMilliseconds(200)));
        Assert.True(watch.ElapsedMilliseconds < 500, $"took {watch.ElapsedMilliseconds} ms");
        Assert.Equal(1, Volatile.Read(ref _slowCalls));

        _now += FileProbe.UnreachableFor + TimeSpan.FromSeconds(1);   // after 30 s it is tried again
        FileProbe.Exists(Offline + "b.mp4", TimeSpan.FromMilliseconds(200));
        Assert.Equal(2, Volatile.Read(ref _slowCalls));
    }

    [Fact]
    public void Local_files_answer_normally()
    {
        var file = Path.Combine(Path.GetTempPath(), "cda-probe-" + Guid.NewGuid().ToString("N") + ".mp3");
        File.WriteAllBytes(file, new byte[] { 1 });
        try
        {
            Assert.True(FileProbe.Exists(file));
            Assert.False(FileProbe.Exists(file + ".missing"));
            Assert.False(FileProbe.Exists(null));
            Assert.False(FileProbe.Exists("  "));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void An_offline_server_does_not_affect_local_drives() 
    {
        FileProbe.Exists(Offline + "a.mp4", TimeSpan.FromMilliseconds(200));
        var file = Path.Combine(Path.GetTempPath(), "cda-probe-" + Guid.NewGuid().ToString("N") + ".mp3");
        File.WriteAllBytes(file, new byte[] { 1 });
        try { Assert.True(FileProbe.Exists(file)); }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Playlist_checks_report_an_offline_server_as_not_found_without_waiting()
    {
        var watch = Stopwatch.StartNew();
        var check = PlaylistManager.CheckFiles(new[] { Offline + "x.mp4", Offline + "y.mp4", Offline + "z.mp4" });
        watch.Stop();

        Assert.Empty(check.Accepted);
        Assert.All(check.Skipped, s => Assert.Contains("not found", s.Reason));
        Assert.True(watch.ElapsedMilliseconds < 4000, $"took {watch.ElapsedMilliseconds} ms"); // one wait, not three
    }
}
