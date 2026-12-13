using Shiyu.Windows;

namespace Shiyu.Windows.Tests;

public class FileTypeIconsTests
{
    [Fact]
    public async Task A_slow_shell_lookup_never_blocks_the_caller_or_runs_twice_for_the_same_extension()
    {
        var caller = Environment.CurrentManagedThreadId;
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var extractor = 0;
        var calls = 0;
        var icons = new FileTypeIcons((_, _) =>
        {
            Interlocked.Increment(ref calls);
            extractor = Environment.CurrentManagedThreadId;
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            return null;
        });
        var first = icons.ForAsync(@"C:\fixture\a.txt", false);
        try
        {
            var other = icons.ForAsync(@"D:\elsewhere\b.TXT", false);
            Assert.Same(first, other);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3)));
            Assert.NotEqual(caller, extractor);
            Assert.False(first.IsCompleted);
        }
        finally { release.Set(); }
        Assert.Null(await first.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Same(first, icons.ForAsync("again.Txt", false));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Full_queue_retains_pending_requests_and_allows_retry_when_capacity_returns()
    {
        using var release = new ManualResetEventSlim();
        var calls = 0;
        var icons = new FileTypeIcons((_, _) =>
        {
            Interlocked.Increment(ref calls);
            release.Wait(TimeSpan.FromSeconds(8));
            return null;
        });
        var types = Enumerable.Range(0, 256).Select(i => icons.ForAsync($"test.ext{i}", false)).ToArray();
        try
        {
            Assert.Same(types[0], icons.ForAsync("another.EXT0", false));
            Assert.True(icons.ForAsync("extra.new", false).IsCompletedSuccessfully);
        }
        finally { release.Set(); }
        await Task.WhenAll(types).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(256, calls);
        await icons.ForAsync("extra.new", false).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(257, calls);
    }

    [Fact]
    public async Task Directories_and_extensionless_files_are_distinct_and_only_type_keys_reach_the_shell()
    {
        var keys = new System.Collections.Concurrent.ConcurrentBag<(bool Folder, string Extension)>();
        var icons = new FileTypeIcons((folder, extension) =>
        {
            keys.Add((folder, extension));
            return null;
        });
        await Task.WhenAll(icons.ForAsync("fixture.csv", true), icons.ForAsync("other", true),
            icons.ForAsync("other", false), icons.ForAsync("fixture.CSV", false));
        Assert.Equal(3, keys.Count);
        Assert.Contains((true, ""), keys);
        Assert.Contains((false, ""), keys);
        Assert.Contains((false, ".csv"), keys);
    }
}
