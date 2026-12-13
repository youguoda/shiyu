using System.Runtime.CompilerServices;
using Shiyu.Core.Tests.Fakes;

namespace Shiyu.Core.Tests;

// Log.Attach 是进程级的；这里既要断言没有误报，也不能抢掉 LogTests 的出口。
[CollectionDefinition("dictionary-log", DisableParallelization = true)]
public sealed class DictionaryLogCollection;

[Collection("dictionary-log")]
public sealed class DictionaryCancellationTests : IDisposable
{
    private static readonly DictionaryCard Card = new("go", null,
        [new DictionarySense("v.", ["去"], ["Go!"], [])]) { Offline = true };
    private readonly MemoryLogSink _log = new();

    public DictionaryCancellationTests() => Log.Attach(_log);
    public void Dispose() => Log.Detach();

    private sealed class Handler(Func<CancellationToken, Task> read) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            await read(token);
            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        }
    }

    private sealed class Model(Func<CancellationToken, Task> read) : IStreamingModel
    {
        public async IAsyncEnumerable<string> StreamAsync(ModelRequest request,
            [EnumeratorCancellation] CancellationToken cancellation)
        {
            yield return """{"senses":[{"definitions":["go"]}]}""";
            await read(cancellation);
        }
    }

    private sealed class Port(Func<CancellationToken, Task<DictionaryCard?>> lookup) : IDictionaryApi
    {
        public int Calls { get; private set; }

        public Task<DictionaryCard?> LookupAsync(string word, CancellationToken cancellation = default)
        {
            Calls++;
            return lookup(cancellation);
        }
    }

    private static async Task<DictionaryCard?> Query(int leg, Func<CancellationToken, Task> read, CancellationToken token)
    {
        using var client = new HttpClient(new Handler(read));
        using var free = new FreeDictionaryApi(client);
        using var llm = new LlmDictionaryApi(new Model(read));
        using var local = new LocalFirstDictionary(new LocalDictionary(""), null, () => new Port(async cancellation =>
        {
            await read(cancellation);
            return Card;
        }));
        return leg switch
        {
            0 => await free.LookupAsync("go", token),
            1 => await llm.LookupAsync("go", token),
            4 => await local.EnrichAsync(Card, token),
            _ => throw new ArgumentOutOfRangeException(nameof(leg)),
        };
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Cancelling_an_active_request_is_not_an_infrastructure_failure(int leg)
    {
        using var caller = new CancellationTokenSource();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Query(leg, token =>
        {
            started.SetResult(token);
            return Task.Delay(Timeout.Infinite, token);
        }, caller.Token);

        var downstream = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        caller.Cancel();

        Assert.True(downstream.IsCancellationRequested);
        Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(_log.Lines);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    public async Task A_pre_cancelled_request_never_starts_the_backend(int leg)
    {
        var calls = 0;
        var result = await Query(leg, _ =>
        {
            calls++;
            return Task.CompletedTask;
        }, new CancellationToken(canceled: true));

        Assert.Equal(0, calls);
        Assert.Null(result);
        Assert.Empty(_log.Lines);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    public async Task An_aborted_read_can_surface_as_a_transport_error(int leg)
    {
        using var caller = new CancellationTokenSource();
        Assert.Null(await Query(leg, _ =>
        {
            caller.Cancel();
            throw new IOException("aborted");
        }, caller.Token));
        Assert.Empty(_log.Lines);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    public async Task An_independent_timeout_or_network_failure_keeps_its_leg(int leg)
    {
        using var caller = new CancellationTokenSource();
        Assert.Null(await Query(leg, _ => throw new TaskCanceledException("timeout"), caller.Token));
        Assert.Null(await Query(leg, _ => throw new HttpRequestException("offline"), caller.Token));
        Assert.Collection(_log.Lines,
            line => Assert.Contains($"error DictionaryLookupFailed leg={leg} ex=TaskCanceledException", line),
            line => Assert.Contains($"error DictionaryLookupFailed leg={leg} ex=HttpRequestException", line));
    }

    [Fact]
    public async Task A_pre_cancelled_request_opens_neither_the_fallback_nor_the_examples()
    {
        var cancelled = new CancellationToken(canceled: true);
        var primary = new Port(_ => Task.FromResult<DictionaryCard?>(null));
        var secondary = new Port(_ => Task.FromResult<DictionaryCard?>(Card));
        var examples = 0;
        using var local = new LocalFirstDictionary(new LocalDictionary(""),
            new FallbackDictionary(primary, secondary), () => { examples++; return secondary; });

        Assert.Null(await local.LookupAsync("go", cancelled));
        Assert.Null(await local.EnrichAsync(Card, cancelled));
        Assert.Equal(0, primary.Calls);
        Assert.Equal(0, secondary.Calls);
        Assert.Equal(0, examples);
        Assert.Empty(_log.Lines);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Caller_cancellation_ends_the_chain_even_if_the_primary_ignores_it(bool lateHit)
    {
        using var caller = new CancellationTokenSource();
        var reply = new TaskCompletionSource<DictionaryCard?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var primary = new Port(_ => reply.Task);
        var secondary = new Port(_ => Task.FromResult<DictionaryCard?>(Card));
        using var chain = new FallbackDictionary(primary, secondary);
        var pending = chain.LookupAsync("go", caller.Token);
        Assert.Equal(1, primary.Calls);
        caller.Cancel();
        reply.SetResult(lateHit ? Card : null);

        Assert.Null(await pending);
        Assert.Equal(0, secondary.Calls);
        Assert.Empty(_log.Lines);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_the_primary_budget_expiring_allows_fallback_and_logs_a_timeout(bool callerCancels)
    {
        using var caller = new CancellationTokenSource();
        using var client = new HttpClient(new Handler(token => Task.Delay(Timeout.Infinite, token)));
        var budget = callerCancels ? TimeSpan.FromMinutes(1) : TimeSpan.FromMilliseconds(80);
        var secondary = new Port(_ => Task.FromResult<DictionaryCard?>(Card));
        using var chain = new FallbackDictionary(new BudgetedDictionary(new FreeDictionaryApi(client), budget), secondary);

        var pending = chain.LookupAsync("go", caller.Token);
        if (callerCancels) caller.Cancel();
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));

        if (callerCancels)
        {
            Assert.Equal(0, secondary.Calls);
            Assert.Null(result);
            Assert.Empty(_log.Lines);
        }
        else
        {
            Assert.Same(Card, result);
            Assert.Equal(1, secondary.Calls);
            Assert.Contains("error DictionaryLookupFailed leg=0 ex=TimeoutException", Assert.Single(_log.Lines));
        }
    }

    [Fact]
    public async Task Cancelling_the_card_after_a_fast_miss_reaches_the_budgeted_model_without_an_error()
    {
        var reading = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new Model(token =>
        {
            reading.SetResult(token);
            return Task.Delay(Timeout.Infinite, token);
        });
        var miss = new Port(_ => Task.FromResult<DictionaryCard?>(null));
        var session = new DictionaryCardSession("go", _ => new LocalFirstDictionary(new LocalDictionary(""),
            new FallbackDictionary(miss, new BudgetedDictionary(new LlmDictionaryApi(model), TimeSpan.FromMinutes(1))), null));

        var pending = session.RequestAsync();
        var token = await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.Cancel();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, miss.Calls);
        Assert.True(token.IsCancellationRequested);
        Assert.Null(session.Card);
        Assert.Empty(_log.Lines);
    }

    [Fact]
    public async Task A_cancelled_budget_or_fallback_does_not_even_start_its_primary()
    {
        var cancelled = new CancellationToken(canceled: true);
        var primary = new Port(_ => Task.FromResult<DictionaryCard?>(Card));
        using var budget = new BudgetedDictionary(primary);
        using var chain = new FallbackDictionary(primary, null);
        Assert.Null(await budget.LookupAsync("go", cancelled));
        Assert.Null(await chain.LookupAsync("go", cancelled));
        Assert.Equal(0, primary.Calls);
        Assert.Empty(_log.Lines);
    }

    [Fact]
    public async Task A_late_example_cannot_enrich_a_cancelled_card()
    {
        using var caller = new CancellationTokenSource();
        var reply = new TaskCompletionSource<DictionaryCard?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var local = new LocalFirstDictionary(new LocalDictionary(""), null, () => new Port(_ => reply.Task));
        var pending = local.EnrichAsync(Card, caller.Token);
        caller.Cancel();
        reply.SetResult(Card);
        Assert.Null(await pending);
        Assert.Empty(_log.Lines);
    }

    [Fact]
    public async Task A_model_returning_a_buffered_card_after_its_budget_is_still_a_timeout()
    {
        var model = new Model(async token =>
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { } // 后端忽略了取消，正常结束枚举
        });
        using var api = new BudgetedDictionary(new LlmDictionaryApi(model), TimeSpan.FromMilliseconds(80));
        Assert.Null(await api.LookupAsync("go").WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("error DictionaryLookupFailed leg=1 ex=TimeoutException", Assert.Single(_log.Lines));
    }
}
