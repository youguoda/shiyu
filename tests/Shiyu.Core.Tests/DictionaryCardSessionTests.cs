namespace Shiyu.Core.Tests;

public class DictionaryCardSessionTests
{
    private static readonly DictionaryCard Local = new("go", null,
        [new DictionarySense("v.", ["去"], [], [])]) { Offline = true };
    private static readonly DictionaryCard Rich = Local with { Senses = [Local.Senses[0] with { Examples = ["Go!"] }] };

    // 故意不理会取消，由测试控制两个阶段何时返回，包括取消后的尾包。
    private sealed class Held : IDictionaryApi, IDictionaryEnricher, IDisposable
    {
        public TaskCompletionSource<DictionaryCard?> Lookup { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<DictionaryCard?> Examples { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken LookupToken { get; private set; }
        public CancellationToken ExamplesToken { get; private set; }
        public int Disposals { get; private set; }

        public Task<DictionaryCard?> LookupAsync(string word, CancellationToken cancellation = default)
        {
            LookupToken = cancellation;
            return Lookup.Task;
        }

        public Task<DictionaryCard?> EnrichAsync(DictionaryCard card, CancellationToken cancellation = default)
        {
            ExamplesToken = cancellation;
            return Examples.Task;
        }

        public void Dispose() => Disposals++;
    }

    [Fact]
    public async Task A_word_shows_local_then_examples_and_is_not_requested_twice()
    {
        var api = new Held();
        api.Lookup.SetResult(Local);
        var opens = 0;
        var session = new DictionaryCardSession("go", _ => { opens++; return api; });
        var shown = new List<DictionaryCard?>();
        session.Updated += () => shown.Add(session.Card);

        var first = session.RequestAsync();
        Assert.Same(Local, Assert.Single(shown));
        Assert.False(first.IsCompleted);
        Assert.True(api.LookupToken.CanBeCanceled);
        Assert.Equal(api.LookupToken, api.ExamplesToken);
        var sameWord = session.RequestAsync();
        api.Examples.SetResult(Rich);
        await Task.WhenAll(first, sameWord);
        session.Cancel();
        await session.RequestAsync();

        Assert.Equal([Local, Rich], shown);
        Assert.Equal(1, opens);
        Assert.Equal(1, api.Disposals);
        Assert.Throws<ObjectDisposedException>(() => api.LookupToken.WaitHandle);
    }

    [Fact]
    public async Task A_cancelled_lookup_cannot_start_examples_or_retire_its_replacement()
    {
        var old = new Held();
        var next = new Held();
        var ports = new Queue<Held>([old, next]);
        var session = new DictionaryCardSession("go", _ => ports.Dequeue());
        var first = session.RequestAsync();
        session.Cancel();
        Assert.True(old.LookupToken.IsCancellationRequested);
        Assert.True(old.LookupToken.WaitHandle.WaitOne(0)); // 旧端口还在退出，令牌源必须仍可用
        Assert.Equal(0, old.Disposals);

        var replacement = session.RequestAsync();
        old.Lookup.SetResult(Local);
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(session.Card);
        Assert.False(old.ExamplesToken.CanBeCanceled);
        Assert.Equal(1, old.Disposals);
        Assert.Throws<ObjectDisposedException>(() => old.LookupToken.WaitHandle);
        session.Cancel();
        Assert.True(next.LookupToken.IsCancellationRequested);
        next.Lookup.SetResult(null);
        await replacement;
        Assert.Equal(1, next.Disposals);
    }

    [Fact]
    public async Task Resuming_an_interrupted_enrichment_reuses_the_local_card_and_rejects_late_examples()
    {
        var old = new Held();
        old.Lookup.SetResult(Local);
        var next = new Held();
        var ports = new Queue<Held>([old, next]);
        var session = new DictionaryCardSession("go", _ => ports.Dequeue());
        var first = session.RequestAsync();
        session.Cancel();
        Assert.True(old.ExamplesToken.IsCancellationRequested);
        Assert.Same(Local, session.Card);

        var replacement = session.RequestAsync();
        Assert.False(next.LookupToken.CanBeCanceled);
        Assert.True(next.ExamplesToken.CanBeCanceled);
        Assert.NotEqual(old.ExamplesToken, next.ExamplesToken);
        next.Examples.SetResult(Rich);
        await replacement;
        old.Examples.SetResult(Local with { Phonetic = "stale" });
        await first;
        Assert.Same(Rich, session.Card);
        Assert.Equal(1, old.Disposals);
        Assert.Equal(1, next.Disposals);
    }
}
