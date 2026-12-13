using Shiyu.Core;

namespace Shiyu.App.Tests;

public sealed class BuildIsolationTests
{
#if DEBUG
    [Fact]
    public void Probe_mutexes_are_stable_and_do_not_embed_directory_names()
    {
        var first = DebugOverrides.ProbeMutexName(@" C:\fixture\a ");
        Assert.Equal(first, DebugOverrides.ProbeMutexName(@"c:\FIXTURE\A"));
        Assert.NotEqual(first, DebugOverrides.ProbeMutexName(@"C:\fixture\b"));
        Assert.Matches("^Shiyu-probe-[A-F0-9]{16}$", first);
    }

    [Fact]
    public async Task Simulated_translation_and_dictionary_do_not_need_a_service()
    {
        var pieces = new List<string>();
        await foreach (var piece in new DebugFakeBackend().TranslateAsync(new("fixture", "English"), default))
            pieces.Add(piece);
        Assert.Equal(["[EN] ", "fixture"], pieces);
        var count = DebugFakeDictionary.Lookups;
        var card = await new DebugFakeDictionary().LookupAsync("fixture");
        Assert.Equal("fixture", card?.Word);
        Assert.Equal(count + 1, DebugFakeDictionary.Lookups);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cancelled_simulation_must_not_emit_a_first_chunk(bool streaming)
    {
        ITranslationBackend backend = streaming ? new DebugStreamingBackend() : new DebugFakeBackend();
        var token = new CancellationToken(canceled: true);
        await using var iterator = backend.TranslateAsync(new("fixture", "English"), token).GetAsyncEnumerator();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await iterator.MoveNextAsync());
    }

    [Fact]
    public async Task A_cancelled_lookup_does_not_count_as_a_dictionary_request()
    {
        var before = DebugFakeDictionary.Lookups;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new DebugFakeDictionary().LookupAsync("fixture", new CancellationToken(true)));
        Assert.Equal(before, DebugFakeDictionary.Lookups);
    }
#else
    [Fact]
    public void Release_has_no_fake_services_or_overridable_inputs()
    {
        var assembly = typeof(DebugOverrides).Assembly;
        foreach (var type in new[] { "DebugFakeBackend", "DebugStreamingBackend", "DebugFakeDictionary" })
            Assert.Null(assembly.GetType("Shiyu.App." + type));
        Assert.False(DebugOverrides.IsProbe);
        Assert.False(DebugOverrides.ProbeClipboard);
        Assert.False(DebugOverrides.FakeBackend);
        Assert.False(DebugOverrides.OpenSettings);
        Assert.False(DebugOverrides.OpenUpdate);
        Assert.False(DebugOverrides.DebugTickCrash);
        Assert.Null(DebugOverrides.ProbeDirectory);
        Assert.Null(DebugOverrides.RelayUrl);
        Assert.Null(DebugOverrides.ProbeCommand);
        Assert.Null(DebugOverrides.ProbeItem);
        Assert.Null(DebugOverrides.ProbeText);
    }
#endif
}
