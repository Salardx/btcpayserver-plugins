using BTCPayServer.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using NeoPaymentWatcher.Chains;

namespace BTCPayServer.Plugins.Chains.Services;

/// <summary>
/// Follows each chain from where it left off, looking only at the addresses and currencies of invoices that can
/// still be paid. With none it just moves the cursor: a payment can only land in a block made after its invoice existed.
/// Most chains are read block by block; a chain whose client is an <see cref="IRangeScanner"/> is read a span at
/// a time and polled at the pace the client asks for. On chains with probabilistic finality the listener stays
/// <see cref="ChainDefinition.FinalityBlocks"/> behind the tip, so what it records is final. One advisory lock
/// per chain keeps two hosts from scanning the same chain at once.
/// Before a turn reads anything, the node must have said that it is on the chain's network
/// (<see cref="ChainRpcProvider{TPlugin}.GetVerifiedClientAsync"/>): from a node of another network nothing is read
/// and the cursor does not move. A cursor that stands far past the newest block of such a node is one of two
/// things. The node is behind its chain: then the listener waits for it, and turns to the chain's other node where
/// there is one. Or the node is up to date and the cursor was written for another chain, by a version that did not
/// ask the node first, or before the chain was started anew: then it would wait for months, so it starts again at
/// the newest block and says so in the log. A node whose newest block stays the same for minutes has stopped
/// following its chain while it still answers; the listener turns to the other node then too.
/// </summary>
public sealed class ChainListener<TPlugin>(
    ChainPluginContext<TPlugin> context,
    ChainRpcProvider<TPlugin> rpc,
    ChainStateStore states,
    ChainActivationService<TPlugin> activation,
    AddressAllocator allocator,
    PaymentRecorder recorder,
    ApplicationDbContextFactory factory,
    ILogger<ChainListener<TPlugin>> logger) : IHostedService where TPlugin : class
{
    internal const int BlocksPerTurn = 50;
    const int InitialBackoffMs = 5_000;
    const int MaximumBackoffMs = 60_000;
    /// <summary>How long the listener leaves a node alone that is on another network, does not say which it is on, or is behind its chain.</summary>
    const int UnreadableNodeRetryMs = 15_000;

    /// <summary>
    /// How long a node's newest block may stay the same before the node counts as standing still. Every chain of
    /// this family makes a block within seconds, so minutes without one mean that the node has stopped following
    /// its chain, or that the chain itself has stopped.
    /// </summary>
    internal static readonly TimeSpan StandsStillAfter = TimeSpan.FromMinutes(2);

    /// <summary>How often at most the log repeats that a node stands still or is behind its chain.</summary>
    static readonly TimeSpan RepeatAfter = TimeSpan.FromMinutes(10);

    const string AnotherNodeIsAsked = " The chain's next node is tried.";

    /// <summary>What a turn did: whether the cursor moved, whether it reached the tip, and how long to wait at least before the next turn.</summary>
    readonly record struct Turn(bool Advanced, bool AtTip, int WaitMs = 0);

    /// <summary>What the listener remembers of a chain's node from turn to turn: its newest block and since when it has been that one.</summary>
    internal sealed class NodeWatch
    {
        long newest = long.MinValue;
        DateTimeOffset since;
        DateTimeOffset turnedAt;
        DateTimeOffset saidItStandsStill = DateTimeOffset.MinValue;
        DateTimeOffset saidItIsBehind = DateTimeOffset.MinValue;

        /// <summary>
        /// Takes the node's newest block as of <paramref name="now"/>. True when it has been the same block for
        /// <see cref="StandsStillAfter"/>, counted from when it first showed or from the last time this said so:
        /// a node that keeps standing still is reported again after the same while.
        /// </summary>
        public bool StandsStill(long newestBlock, DateTimeOffset now)
        {
            if (newestBlock != newest)
            {
                newest = newestBlock;
                since = turnedAt = now;
                return false;
            }
            if (now - turnedAt < StandsStillAfter)
                return false;
            turnedAt = now;
            return true;
        }

        /// <summary>How long the newest block has been the same one.</summary>
        public TimeSpan Still(DateTimeOffset now) => now - since;

        /// <summary>Whether the log may say now that the node stands still: the first time, and then once in <see cref="RepeatAfter"/>.</summary>
        public bool MaySayItStandsStill(DateTimeOffset now) => Due(ref saidItStandsStill, now);

        /// <summary>The same for a node that is behind its chain, counted on its own: the one must not keep the other out of the log.</summary>
        public bool MaySayItIsBehind(DateTimeOffset now) => Due(ref saidItIsBehind, now);

        static bool Due(ref DateTimeOffset saidAt, DateTimeOffset now)
        {
            if (now - saidAt < RepeatAfter)
                return false;
            saidAt = now;
            return true;
        }
    }

    CancellationTokenSource? cts;
    Task workers = Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        workers = Task.WhenAll(context.Chains.Select(chain => Loop(chain.Id, cts.Token)));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        cts?.Cancel();
        try
        {
            await workers.WaitAsync(cancellationToken);
        }
        // A shutdown deadline is expected; letting it escape makes BTCPay count the restart as a plugin crash.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || cts?.IsCancellationRequested is true)
        {
        }
    }

    async Task Loop(string chainId, CancellationToken token)
    {
        var backoff = InitialBackoffMs;
        var watch = new NodeWatch();
        while (!token.IsCancellationRequested)
        {
            var delay = 1000;
            try
            {
                if (!context.TryGetChain(chainId, out var chain))
                    break;
                var key = ChainStateStore.ListenerStateKey(chain);
                if (!await activation.IsActivatedAsync(chainId, token) && await states.Get(key) is null)
                {
                    delay = 30_000;
                }
                else
                {
                    var turn = new Turn(false, false);
                    await WithChainLock(chainId, async () => turn = await Scan(chain, key, watch, token), token);
                    var poll = rpc.GetClient(chainId) is IRangeScanner ranged ? (int)ranged.PollInterval.TotalMilliseconds : 0;
                    delay = turn.Advanced && !turn.AtTip ? 0 : Math.Max(turn.Advanced ? 0 : delay, poll);
                    delay = Math.Max(delay, turn.WaitMs);
                }
                backoff = InitialBackoffMs;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (IsRateLimit(ex))
            {
                delay = backoff;
                backoff = Math.Min(backoff * 2, MaximumBackoffMs);
                logger.LogWarning("{Chain}: node is throttling; retrying in {Delay} ms", chainId, delay);
            }
            catch (ChainNodeUnverifiedException ex)
            {
                // Another network's node, or one that does not answer: the cursor stays where it is and nothing was read.
                delay = UnreadableNodeRetryMs;
                logger.LogWarning("{Chain}: the node is not read and the checkpoint is kept: {Reason}", chainId, ex.Message);
            }
            catch (Exception ex)
            {
                delay = 5000;
                // Whatever broke the turn, the node says again which network it is on before the next turn reads it.
                rpc.AskNodeAgain(chainId);
                logger.LogError(ex, "{Chain}: scan interrupted; the checkpoint is kept and the block is retried", chainId);
            }
            try
            {
                if (delay > 0)
                    await Task.Delay(delay, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
        }
    }

    /// <summary>Scans up to <see cref="BlocksPerTurn"/> new blocks, or one span of a range scanner. Says whether the cursor moved and whether it reached the tip.</summary>
    async Task<Turn> Scan(ChainDefinition chain, string key, NodeWatch watch, CancellationToken token)
    {
        // The node first: its network is asked before its blocks are read or the cursor follows its height.
        var client = await rpc.GetVerifiedClientAsync(chain.Id, token);
        var tip = (long)await client.GetTipAsync(token);
        rpc.NoteNewestBlock(chain.Id, tip);
        var now = DateTimeOffset.UtcNow;
        if (watch.StandsStill(tip, now))
        {
            // The node answers every call, and its newest block has been the same one for minutes: no call fails,
            // so the client stays with it by itself, and every payment made meanwhile goes unseen. Where the chain
            // has another node, that one is asked from the next turn on, after it has said which network it is on.
            var turned = rpc.UseAnotherNode(chain.Id);
            if (watch.MaySayItStandsStill(now))
                logger.LogWarning(
                    "{Chain}: the node's newest block, {Tip}, has been the same for {Minutes:0} minutes. The node has stopped following its chain, unless the chain itself has stopped; " +
                    "payments made meanwhile are read once the blocks are there.{Next}",
                    chain.Id, tip, watch.Still(now).TotalMinutes, turned ? AnotherNodeIsAsked : "");
            if (turned)
                return new Turn(false, true);
        }
        var ceiling = tip - chain.FinalityBlocks;
        var state = await states.Get(key);
        if (state is null)
        {
            // Start at the tip: older blocks cannot hold a payment for an invoice that did not exist.
            state = new ListenerState { LastBlockIndex = ceiling - 1, UpdatedAt = DateTimeOffset.UtcNow };
            await states.Save(key, state);
            logger.LogInformation("{Chain}: starting at block {Block}", chain.Id, ceiling);
        }
        if (ChainPosition.IsAhead(state.LastBlockIndex, tip, chain.SyncTolerance))
        {
            // The cursor is far past the newest block of a node that is on this chain's network. A node that is
            // behind its chain gets there by itself, and its newest block is old: the listener waits for it, and
            // asks the chain's other node meanwhile, where there is one. A node whose newest block was made now is
            // up to date, so the cursor is the wrong one: it names a height of another chain. Waiting would last
            // until this chain grew that high.
            if (!ChainPosition.IsCurrent(await NewestBlockTime(client, tip, token), now))
            {
                var turned = rpc.UseAnotherNode(chain.Id);
                if (watch.MaySayItIsBehind(now))
                    logger.LogWarning(
                        "{Chain}: the checkpoint, block {Checkpoint}, stands far past the node's newest block, {Tip}, and that block is not shown to be of the last minutes: " +
                        "the node is taken to be behind its chain. Nothing is read until it gets there.{Next}",
                        chain.Id, state.LastBlockIndex, tip, turned ? AnotherNodeIsAsked : "");
                return new Turn(false, true, UnreadableNodeRetryMs);
            }
            logger.LogWarning(
                "{Chain}: the checkpoint, block {Checkpoint}, stands far past the newest block, {Tip}, of a node that is on the right network and up to date, " +
                "so it was written for another chain: while a node of another network was set, or before this chain was started anew. Reading starts again at block {Start}. " +
                "Whatever was paid while the checkpoint was wrong was not read: settle those invoices by hand.",
                chain.Id, state.LastBlockIndex, tip, ceiling);
            state = new ListenerState { LastBlockIndex = ceiling - 1, UpdatedAt = DateTimeOffset.UtcNow };
            await states.Save(key, state);
        }
        if (state.LastBlockIndex >= ceiling)
            return new Turn(false, true);

        // Only what an open invoice waits for is read: its addresses, and the currencies with an open invoice.
        var watched = new HashSet<string>(StringComparer.Ordinal);
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (var method in chain.PaymentMethods)
        {
            var claims = await allocator.OpenClaims(chain.PaymentMethodId(method));
            if (claims.Length > 0)
                tokens.Add(method.TokenHash);
            foreach (var claim in claims)
                watched.Add(claim.Key);
        }
        if (watched.Count == 0)
        {
            state.LastBlockIndex = ceiling;
            state.UpdatedAt = DateTimeOffset.UtcNow;
            await states.Save(key, state);
            return new Turn(true, true);
        }

        if (client is IRangeScanner ranged)
        {
            var span = Math.Min(ceiling, state.LastBlockIndex + ranged.MaxBlocksPerRange);
            var range = await ranged.ScanRangeAsync((uint)(state.LastBlockIndex + 1), (uint)span, watched, tokens, token);
            // A client may hand back transfers of blocks before the span it was asked for, read again on purpose.
            // They cannot pay an invoice that took their address since: a claim counts only the blocks made after
            // it took the address (AddressAllocator.NewestBlockBefore).
            foreach (var transfer in range.Transfers)
                await recorder.RecordAsync(chain, transfer, method => rpc.DecimalsForRecordingAsync(chain, method, transfer, token));
            state.LastBlockIndex = span;
            state.LastBlockTime = range.ToTime;
            state.UpdatedAt = DateTimeOffset.UtcNow;
            await states.Save(key, state);
            return new Turn(true, span >= ceiling);
        }

        var end = Math.Min(ceiling, state.LastBlockIndex + BlocksPerTurn);
        for (var index = state.LastBlockIndex + 1; index <= end; index++)
        {
            token.ThrowIfCancellationRequested();
            var block = await client.ScanBlockAsync((uint)index, watched, tokens, token);
            foreach (var transfer in block.Transfers)
                await recorder.RecordAsync(chain, transfer, method => rpc.DecimalsForRecordingAsync(chain, method, transfer, token));
            state.LastBlockIndex = index;
            state.LastBlockTime = block.Time;
            state.UpdatedAt = DateTimeOffset.UtcNow;
            await states.Save(key, state);
        }
        return new Turn(true, end >= ceiling);
    }

    /// <summary>
    /// The time of the node's newest block, or null when the node does not give it: a client that cannot tell, or
    /// a node that names a newest block and then does not have it, as one node behind a shared address may. Either
    /// way the node is not shown to be up to date, and the listener waits. A node that is throttling is left to the
    /// loop, which backs off.
    /// </summary>
    static async Task<long?> NewestBlockTime(IChainClient client, long tip, CancellationToken token)
    {
        try
        {
            return await client.GetBlockTimeAsync((uint)tip, token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && !IsRateLimit(ex))
        {
            return null;
        }
    }

    async Task WithChainLock(string chainId, Func<Task> action, CancellationToken cancellationToken)
    {
        await using var context = factory.CreateContext();
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var lockKey = $"Chains.Listener.{chainId}";
        await context.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", cancellationToken);
        await action();
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Whether a failure says that the node is throttling: HTTP 429 by its status code or by the number in the
    /// error's words, or a node's own words for a rate limit. The number counts only where it stands by itself: a
    /// block number, a port or a hash that happens to hold those digits is not a throttle.
    /// </summary>
    internal static bool IsRateLimit(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests })
                return true;
            var message = current.Message;
            if (NamesStatus429(message) || message.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase)
                || message.Contains("rate limit", StringComparison.OrdinalIgnoreCase) || message.Contains("request limit", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>Whether the text holds 429 as a number of its own, with no letter or digit on either side.</summary>
    static bool NamesStatus429(string message)
    {
        for (var at = message.IndexOf("429", StringComparison.Ordinal); at >= 0; at = message.IndexOf("429", at + 1, StringComparison.Ordinal))
        {
            var joinedBefore = at > 0 && char.IsAsciiLetterOrDigit(message[at - 1]);
            var joinedAfter = at + 3 < message.Length && char.IsAsciiLetterOrDigit(message[at + 3]);
            if (!joinedBefore && !joinedAfter)
                return true;
        }
        return false;
    }
}
