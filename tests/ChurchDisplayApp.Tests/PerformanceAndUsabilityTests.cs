using System.IO;
using System.Text.Json;
using ChurchDisplayApp.Models;
using ChurchDisplayApp.Services;
using Xunit;

namespace ChurchDisplayApp.Tests;

/// <summary>Phase 5 tasks 20 and 23: background loading and consistent file validation. Temp files only.</summary>
public sealed class PlaylistLoadingAndValidationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cda-p5-" + Guid.NewGuid().ToString("N"));

    public PlaylistLoadingAndValidationTests() => Directory.CreateDirectory(_dir);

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

    [Fact]
    public async Task Background_load_replaces_the_list()
    {
        var pm = new PlaylistManager();
        var file = Playlist("a.cdplaylist", Media("one.mp3"), Media("two.mp4"));

        var problems = await pm.LoadPlaylistAsync(file);

        Assert.Empty(problems);
        Assert.Equal(2, pm.Items.Count);
        Assert.Equal(file, pm.CurrentFilePath);
    }

    [Fact]
    public async Task Superseded_load_does_not_touch_the_list_and_the_newest_wins()
    {
        var pm = new PlaylistManager();
        var gate = new SupersedingRequestGate();
        var first = Playlist("first.cdplaylist", Media("f.mp3"));
        var second = Playlist("second.cdplaylist", Media("s1.mp3"), Media("s2.mp3"));

        var firstToken = gate.Begin();
        var firstLoad = pm.LoadPlaylistAsync(first, firstToken);
        var secondLoad = pm.LoadPlaylistAsync(second, gate.Begin()); // operator opened another file

        await secondLoad;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstLoad);

        Assert.Equal(second, pm.CurrentFilePath);
        Assert.Equal(2, pm.Items.Count);
    }

    [Fact]
    public async Task Failed_load_keeps_the_current_playlist()
    {
        var pm = new PlaylistManager();
        await pm.LoadPlaylistAsync(Playlist("good.cdplaylist", Media("keep.mp3")));

        var broken = Path.Combine(_dir, "broken.cdplaylist");
        File.WriteAllText(broken, "{ nope");
        await Assert.ThrowsAsync<InvalidOperationException>(() => pm.LoadPlaylistAsync(broken));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            pm.LoadPlaylistAsync(@"\\no-such-server-cda-test\share\list.cdplaylist"));

        Assert.Single(pm.Items);
        Assert.EndsWith("good.cdplaylist", pm.CurrentFilePath);
    }

    [Fact]
    public void Mixed_files_add_only_the_usable_ones_and_explain_the_rest()
    {
        var pm = new PlaylistManager();
        var good = Media("hymn.mp3");
        var text = Media("notes.txt");
        var missing = Path.Combine(_dir, "gone.mp4");

        var result = pm.AddFiles(new[] { good, text, missing, _dir }, 0.7);

        Assert.Single(pm.Items);
        Assert.Equal(0.7, pm.Items[0].Volume, 3);
        Assert.Equal(new[] { good }, result.Accepted);
        Assert.Equal(3, result.Skipped.Count);
        Assert.Contains(result.Skipped, s => s.Path == text && s.Reason.Contains("not a supported"));
        Assert.Contains(result.Skipped, s => s.Path == missing && s.Reason.Contains("not found"));
        Assert.Contains(result.Skipped, s => s.Path == _dir && s.Reason.Contains("folder"));

        var message = PlaylistManager.DescribeAdd(result.Accepted.Count, result.Skipped);
        Assert.StartsWith("Added 1 item. Skipped 3 files", message);
        Assert.Contains("notes.txt", message);
    }

    [Fact]
    public void Entirely_invalid_selection_adds_nothing_and_says_so()
    {
        var pm = new PlaylistManager();
        pm.Items.Add(new PlaylistItem(Media("existing.mp3")));

        var check = PlaylistManager.CheckFiles(new[] { Media("a.docx"), Media("b.txt") });

        Assert.Empty(check.Accepted);
        Assert.StartsWith("Nothing was added.", PlaylistManager.DescribeAdd(0, check.Skipped));
        Assert.Single(pm.Items); // checking never changes the list
    }

    [Fact]
    public void Long_skip_lists_are_summarised()
    {
        var skipped = Enumerable.Range(1, 5).Select(i => new SkippedFile($@"C:\x\f{i}.txt", "bad")).ToList();
        Assert.EndsWith("and 2 more).", PlaylistManager.DescribeAdd(2, skipped));
    }

    [Fact]
    public async Task Background_check_gives_the_same_answer_as_the_direct_check()
    {
        var files = new[] { Media("x.mp3"), Media("y.txt"), Path.Combine(_dir, "gone.mov") };
        var direct = PlaylistManager.CheckFiles(files);
        var background = await PlaylistManager.CheckFilesAsync(files);

        Assert.Equal(direct.Accepted, background.Accepted);
        Assert.Equal(direct.Skipped, background.Skipped);
    }

    [Fact]
    public void Checked_files_insert_at_the_drop_position_clamped_to_the_list()
    {
        var pm = new PlaylistManager();
        pm.Items.Add(new PlaylistItem(Media("a.mp3")));
        pm.Items.Add(new PlaylistItem(Media("c.mp3")));

        var added = pm.AddCheckedFiles(new[] { Media("b.mp3") }, 1.0, insertAt: 1);
        pm.AddCheckedFiles(new[] { Media("z.mp3") }, 1.0, insertAt: 99); // list shrank while checking

        Assert.Equal(1, added);
        Assert.Equal(new[] { "a.mp3", "b.mp3", "c.mp3", "z.mp3" }, pm.Items.Select(i => i.FileName));
    }
}

/// <summary>Phase 5 task 22: slots that inherit the service default.</summary>
public class ServiceSlotVolumeTests
{
    [Fact]
    public void Inheriting_slot_follows_every_default_change()
    {
        var slot = new ServiceSlot();
        Assert.True(ServiceSlotVolumes.IsInherited(slot));
        Assert.Equal(0.8, ServiceSlotVolumes.Effective(slot, 0.8), 3);
        Assert.Equal(0.3, ServiceSlotVolumes.Effective(slot, 0.3), 3);
        Assert.True(ServiceSlotVolumes.IsInherited(slot)); // showing it did not make it an override
    }

    [Fact]
    public void Override_ignores_the_default_until_reset()
    {
        var slot = new ServiceSlot();
        ServiceSlotVolumes.SetOverride(slot, 0.45);

        Assert.False(ServiceSlotVolumes.IsInherited(slot));
        Assert.Equal(0.45, ServiceSlotVolumes.Effective(slot, 0.9), 3);

        ServiceSlotVolumes.ResetToDefault(slot);
        Assert.True(ServiceSlotVolumes.IsInherited(slot));
        Assert.Equal(0.9, ServiceSlotVolumes.Effective(slot, 0.9), 3);
    }

    [Fact]
    public void Inherited_and_override_survive_save_and_reopen()
    {
        var slots = new[] { new ServiceSlot { DisplayName = "Inherit" }, new ServiceSlot { DisplayName = "Own" } };
        ServiceSlotVolumes.SetOverride(slots[1], 0.6);

        var reopened = JsonSerializer.Deserialize<ServiceSlot[]>(JsonSerializer.Serialize(slots))!;

        Assert.True(ServiceSlotVolumes.IsInherited(reopened[0]));
        Assert.Equal(0.25, ServiceSlotVolumes.Effective(reopened[0], 0.25), 3);
        Assert.Equal(0.6, ServiceSlotVolumes.Effective(reopened[1], 0.25), 3);
    }

    [Fact]
    public void Values_are_clamped() =>
        Assert.Equal(1.0, ServiceSlotVolumes.Effective(new ServiceSlot { DefaultVolume = 3 }, 0.5), 3);
}
