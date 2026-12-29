using System.ComponentModel;
using Shiyu.Core;

namespace Shiyu.App.Tests;

/// <summary>
/// O-36's image-original half: the render path reads the shared
/// <see cref="FileExistenceCache"/> instead of probing the disk, and the
/// background verdict lands in the card in place so the tray and the preview
/// header follow it.
/// </summary>
public sealed class FileProbeWiringTests
{
    private static Entry Image(string path)
        => new(1, "picture", null, DateTimeOffset.UtcNow) { Kind = EntryKind.Image, OriginalPath = path };

    private static EntryItem Item(Entry entry, FileExistenceCache? cache)
        => EntryItem.From(entry, null, _ => null, showIcon: false, query: null, cache);

    [Fact]
    public void An_unknown_image_original_renders_as_draggable_when_the_list_row_is_built()
    {
        var (cache, _) = Cache();
        var missingOnDisk = Path.Combine(Path.GetTempPath(), $"shiyu-missing-{Guid.NewGuid():N}.png");

        // No verdict yet: the row trusts the cache's "unknown renders alive"
        // rule and never asks the disk while the list is being built.
        var item = Item(Image(missingOnDisk), cache);

        Assert.True(item.CanDrag);
    }

    [Fact]
    public void A_fresh_missing_verdict_disables_dragging_without_the_row_rechecking_the_disk()
    {
        var (cache, _) = Cache();
        var path = Path.Combine(Path.GetTempPath(), $"shiyu-live-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, [1, 2, 3]);
        try
        {
            // A previous view showed the original present; then retention
            // removes the file while the cache still holds its fresh verdict.
            cache.Record(path, exists: true, isDirectory: false);
            File.Delete(path);

            Assert.True(Item(Image(path), cache).CanDrag);

            cache.Record(path, exists: false, isDirectory: false);
            var row = Item(Image(path), cache);
            Assert.False(row.CanDrag);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_row_without_an_original_path_cannot_be_dragged()
    {
        var (cache, _) = Cache();

        Assert.False(Item(Image(string.Empty), cache).CanDrag);
        Assert.False(Item(new Entry(2, "text", null, DateTimeOffset.UtcNow), cache).CanDrag);
    }

    [Fact]
    public void The_card_announces_a_background_verdict_so_the_tray_and_preview_follow_it()
    {
        var card = new BarCard { Id = 1, Kind = EntryKind.Image, Text = "picture", HasOriginal = true };
        var changed = new List<string?>();
        ((INotifyPropertyChanged)card).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        card.HasOriginal = false;

        Assert.Equal([nameof(BarCard.HasOriginal)], changed);
        Assert.False(card.HasOriginal);
    }

    private static (FileExistenceCache Cache, Clock Time) Cache()
    {
        var time = new Clock();
        return (new FileExistenceCache(TimeSpan.FromSeconds(15), time.Get), time);
    }

    private sealed class Clock
    {
        public long Now = 1_000;

        public long Get() => Now;
    }
}
