using System.Collections.Concurrent;
using System.Collections.Immutable;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Plugins.Chains.Evm;
using BTCPayServer.Plugins.Chains.Near;
using BTCPayServer.Plugins.Chains.Solana;
using NeoPaymentWatcher.Chains;
using NeoPaymentWatcher.Chains.Evm;
using NeoPaymentWatcher.Neo;

namespace BTCPayServer.Plugins.Chains.Services;

public sealed class ChainRpcSummary
{
    public required string ChainId { get; init; }
    public required string DisplayName { get; init; }
    public bool RpcAvailable { get; set; }
    public bool Synced { get; set; }
    public long? LatestBlockOnNode { get; set; }
    public long? LatestBlockScanned { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public bool Available => RpcAvailable && Synced;
}

public sealed class ChainSyncStatus : ISyncStatus
{
    public required string PaymentMethodId { get; set; }
    public required ChainRpcSummary Summary { get; init; }
    public bool Available => Summary.Available;
}

/// <summary>
/// The node of a chain could not be shown to be on that chain's network: it answered for another network, or it did
/// not answer. Nothing is read from such a node and the listener's position does not follow it. The message is the
/// reason as the node's client gave it.
/// </summary>
public sealed class ChainNodeUnverifiedException(string message, Exception inner) : Exception(message, inner);

/// <summary>Where the listener's position stands against the newest block of its node.</summary>
public static class ChainPosition
{
    /// <summary>Whether the position is further past the node's newest block than <paramref name="tolerance"/> allows.</summary>
    public static bool IsAhead(long position, long tip, long tolerance) => position - tip > tolerance;

    /// <summary>Whether the position is within <paramref name="tolerance"/> blocks of the node's newest block, on either side.</summary>
    public static bool InStep(long position, long tip, long tolerance) => tip - position <= tolerance && !IsAhead(position, tip, tolerance);

    /// <summary>
    /// How close to the server's clock a node's newest block must be for the node to count as up to date with its
    /// chain. It is half of the ten minutes of blocks that <see cref="ChainDefinition.SyncTolerance"/> allows: as
    /// long as the chain makes its blocks no more than twice as fast as its definition says, a node that is behind
    /// by more than that tolerance shows a newest block older than this and is not taken for one that is up to
    /// date. A server whose clock is off by more than this takes no node for up to date and waits. Taking a node
    /// of the right network for up to date when it is not costs time and no payment: the listener then starts
    /// again at a lower block of the same chain and reads from there what it has read before.
    /// </summary>
    public static readonly TimeSpan CurrentWithin = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Whether a node whose newest block carries this time (Unix milliseconds) is up to date with its chain. A node
    /// that is still catching up, or has stopped, shows an old block; a client that cannot tell the time gives null,
    /// and then nothing is assumed.
    /// </summary>
    public static bool IsCurrent(long? newestBlockTime, DateTimeOffset now)
    {
        if (newestBlockTime is not { } milliseconds || milliseconds <= 0 || milliseconds > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
            return false;
        return (now - DateTimeOffset.FromUnixTimeMilliseconds(milliseconds)).Duration() <= CurrentWithin;
    }
}

/// <summary>One chain client per chain, rebuilt when settings change, plus the health summary the UI and the handlers consult.</summary>
public sealed class ChainRpcProvider<TPlugin> where TPlugin : class
{
    readonly ChainPluginContext<TPlugin> context;
    readonly EventAggregator events;
    readonly ChainStateStore states;
    readonly ILoggerFactory loggers;
    readonly ConcurrentDictionary<(string ChainId, string TokenHash), (TokenCheck Check, DateTimeOffset At)> tokenChecks = new();
    readonly ConcurrentDictionary<(string ChainId, string TxId, int NotifyIndex), DateTimeOffset> waitingPayments = new();
    readonly ConcurrentDictionary<string, (IChainClient Client, DateTimeOffset At)> verified = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, long> newestBlocks = new(StringComparer.Ordinal);
    ImmutableDictionary<string, IChainClient> clients = ImmutableDictionary<string, IChainClient>.Empty;

    public ChainRpcProvider(ChainPluginContext<TPlugin> context, EventAggregator events, ChainStateStore states, ILoggerFactory loggers)
    {
        this.context = context;
        this.events = events;
        this.states = states;
        this.loggers = loggers;
        events.Subscribe<ChainSettingsChanged>(e =>
        {
            if (e.PluginId == this.context.PluginId)
                LoadClients();
        });
        LoadClients();
    }

    /// <summary>Health per chain id.</summary>
    public ConcurrentDictionary<string, ChainRpcSummary> Summaries { get; } = new();

    public IChainClient GetClient(string chainId) => clients[chainId];

    /// <summary>How long a node's answer about its network stands before the node is asked again.</summary>
    internal TimeSpan VerifyNetworkEvery { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The chain's client, once its node has said which network it is on and that is this chain's. The listener
    /// reads blocks through nothing else: addresses and the contracts of GAS and NEO are the same on every Neo N3
    /// network, and EVM addresses on every EVM chain, so a transfer on another network to an address an open invoice
    /// holds would look like its payment, and the listener's position would follow another chain's height. The
    /// answer stands for <see cref="VerifyNetworkEvery"/> and for the client it was given by: new node settings
    /// make a new client, which is asked afresh. A node that answers for another network, or not at all, throws
    /// <see cref="ChainNodeUnverifiedException"/>. The clients of Neo and EVM chains also put the question to each
    /// of their nodes before anything else is asked of it, so a call that moves on from a node that fails stays on
    /// the network; the NEAR and Solana clients ask the node in use only.
    /// </summary>
    public async Task<IChainClient> GetVerifiedClientAsync(string chainId, CancellationToken cancellationToken)
    {
        var client = GetClient(chainId);
        if (verified.TryGetValue(chainId, out var known) && ReferenceEquals(known.Client, client) && DateTimeOffset.UtcNow - known.At < VerifyNetworkEvery)
            return client;
        try
        {
            await client.VerifyNetworkAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            verified.TryRemove(chainId, out _);
            throw new ChainNodeUnverifiedException(ex.Message, ex);
        }
        verified[chainId] = (client, DateTimeOffset.UtcNow);
        return client;
    }

    /// <summary>
    /// What the chain's node said about its network stands no longer: the next caller of
    /// <see cref="GetVerifiedClientAsync"/> asks again. For the listener, when a turn has failed: whatever broke it,
    /// the node says which network it is on before the next turn reads it.
    /// </summary>
    public void AskNodeAgain(string chainId) => verified.TryRemove(chainId, out _);

    /// <summary>
    /// Turns the chain's client to another of its nodes, where it has one (<see cref="IChainClient.UseAnotherNode"/>).
    /// That node has not said which network it is on, so the answer of the node before it stands no longer: the
    /// next caller of <see cref="GetVerifiedClientAsync"/> asks first. False when the client stays with its node.
    /// </summary>
    public bool UseAnotherNode(string chainId)
    {
        if (!GetClient(chainId).UseAnotherNode())
            return false;
        verified.TryRemove(chainId, out _);
        return true;
    }

    /// <summary>
    /// Remembers the newest block a node of the chain has just reported. The listener says it every turn and the
    /// health check every time it runs, both after the node has said which network it is on. The last word stands,
    /// also when it is lower than the one before: two nodes behind one address can be a block apart.
    /// </summary>
    public void NoteNewestBlock(string chainId, long newestBlock) => newestBlocks[chainId] = newestBlock;

    /// <summary>
    /// The newest block a node of the chain was last seen to have; null before any was asked. It is a block that
    /// was there at some moment before now, which is what an invoice's address is marked with when it is taken
    /// (<see cref="AddressAllocator.NewestBlockBefore"/>).
    /// </summary>
    public long? NewestBlockSeen(string chainId) => newestBlocks.TryGetValue(chainId, out var newest) ? newest : null;

    public bool IsAvailable(string chainId) =>
        Summaries.TryGetValue(chainId, out var summary) && summary.Available;

    /// <summary>How long a check that could not be made stands before the chain is asked again: a token that cannot be read must not cost every invoice a round of calls.</summary>
    internal TimeSpan RetryUnknownAfter { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long the listener waits at a payment in a token it cannot confirm before it leaves that one payment to be settled by hand.</summary>
    internal TimeSpan GiveUpAfter { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// The decimals check of a token whose contract a setting named (<see cref="TokenChecks"/>). What the chain said
    /// stands for the life of the process: the answer came from a node that proved to be on the right network, and a
    /// contract keeps its decimals. A question that failed is asked again after <see cref="RetryUnknownAfter"/>.
    /// </summary>
    public async Task<TokenCheck> CheckTokenAsync(ChainDefinition chain, PaymentMethodDefinition method, CancellationToken cancellationToken)
    {
        if (!method.Configured)
            return TokenCheck.Fine;
        var key = (chain.Id, method.TokenHash);
        if (tokenChecks.TryGetValue(key, out var known)
            && (known.Check.State != TokenCheckState.Unknown || DateTimeOffset.UtcNow - known.At < RetryUnknownAfter))
            return known.Check;
        var check = await TokenChecks.CheckAsync(GetClient(chain.Id), chain, method, cancellationToken);
        tokenChecks[key] = (check, DateTimeOffset.UtcNow);
        if (!check.Verified)
            loggers.CreateLogger<ChainRpcProvider<TPlugin>>().LogWarning("{Chain}: {Problem}", chain.Id, check.Problem);
        return check;
    }

    /// <summary>
    /// The same with a deadline, for a caller a customer is waiting on: a node that does not answer in time counts
    /// as one that could not be asked, and nothing is kept, so the next caller asks again.
    /// </summary>
    public async Task<TokenCheck> CheckTokenAsync(ChainDefinition chain, PaymentMethodDefinition method, TimeSpan deadline)
    {
        using var limit = new CancellationTokenSource(deadline);
        try
        {
            return await CheckTokenAsync(chain, method, limit.Token);
        }
        catch (OperationCanceledException)
        {
            return TokenCheck.Unknown(
                $"{method.DisplayName} is off until {chain.DisplayName} confirms the decimals of the contract {method.TokenHash}: the node did not answer within {deadline.TotalSeconds:0} seconds.");
        }
    }

    /// <summary>
    /// The decimals to count a payment with, asked when a transfer is about to be recorded on an invoice. A built-in
    /// token has its own. A token whose contract a setting named is counted with what the chain reports: its invoice
    /// may be open from before a restart changed the setting, and then the chain is right and the setting is not.
    /// While the chain cannot be asked this throws, so the listener keeps its place and reads the block again. After
    /// <see cref="GiveUpAfter"/> it returns null and says so in the log: that one payment is left to be settled by
    /// hand, because a listener that waited longer would hold back every other payment of the chain. It is asked
    /// only for a transfer that matches an open invoice, so a transfer nobody is waiting for can hold nothing up.
    /// </summary>
    public async Task<int?> DecimalsForRecordingAsync(ChainDefinition chain, PaymentMethodDefinition method, TokenTransfer transfer, CancellationToken cancellationToken)
    {
        if (!method.Configured)
            return method.Decimals;
        var waiting = (chain.Id, transfer.TxId, transfer.NotifyIndex);
        var check = await CheckTokenAsync(chain, method, cancellationToken);
        if (check.ChainDecimals is { } decimals)
        {
            waitingPayments.TryRemove(waiting, out _);
            return decimals;
        }
        var since = waitingPayments.GetOrAdd(waiting, DateTimeOffset.UtcNow);
        if (DateTimeOffset.UtcNow - since < GiveUpAfter)
            throw new InvalidOperationException($"{check.Problem} A payment in it waits in block {transfer.BlockIndex}, transaction {transfer.TxId}; the block is read again.");
        waitingPayments.TryRemove(waiting, out _);
        loggers.CreateLogger<ChainRpcProvider<TPlugin>>().LogError(
            "{Chain}: {Problem} The payment of {Units} base units in transaction {Tx} (block {Block}) to {Address} is NOT recorded: settle its invoice by hand.",
            chain.Id, check.Problem, transfer.Amount, transfer.TxId, transfer.BlockIndex, transfer.To);
        return null;
    }

    void LoadClients()
    {
        lock (this)
        {
            clients = context.Chains.ToImmutableDictionary(chain => chain.Id, Create, StringComparer.Ordinal);
        }
    }

    IChainClient Create(ChainDefinition chain) => chain.Kind switch
    {
        ChainProfile.Evm when chain.NativeTransferLog is not null => new EvmLogChainClient(chain.ToChainProfile(), loggers.CreateLogger<EvmLogChainClient>()),
        ChainProfile.Evm => new EvmChainClient(chain.ToChainProfile(), loggers.CreateLogger<EvmChainClient>()),
        ChainProfile.Near => new NearChainClient(chain.ToChainProfile(), loggers.CreateLogger<NearChainClient>()),
        ChainProfile.Solana => new SolanaChainClient(chain.ToChainProfile(), loggers.CreateLogger<SolanaChainClient>()),
        _ => new NeoChainClient(chain.ToChainProfile(), loggers.CreateLogger<NeoChainClient>()),
    };

    /// <summary>
    /// Node reachable, right network, and the listener's position within <see cref="ChainDefinition.SyncTolerance"/>
    /// of the node's newest block, behind it or ahead of it. A position far ahead means that the node is behind its
    /// chain, or that the position was written for another chain: nothing is read until the two meet, so no invoice
    /// may be offered, and the summary says what stands where.
    /// </summary>
    public async Task UpdateSummary(string chainId, CancellationToken cancellationToken)
    {
        if (!context.TryGetChain(chainId, out var chain))
            return;
        var summary = new ChainRpcSummary { ChainId = chain.Id, DisplayName = chain.DisplayName, UpdatedAt = DateTimeOffset.UtcNow };
        try
        {
            var client = await GetVerifiedClientAsync(chainId, cancellationToken);
            var tip = (long)await client.GetTipAsync(cancellationToken);
            NoteNewestBlock(chainId, tip);
            var state = await states.Get(ChainStateStore.ListenerStateKey(chain));
            summary.LatestBlockOnNode = tip;
            summary.LatestBlockScanned = state?.LastBlockIndex;
            summary.RpcAvailable = true;
            summary.Synced = state is not null && ChainPosition.InStep(state.LastBlockIndex, tip, chain.SyncTolerance);
            if (state is not null && ChainPosition.IsAhead(state.LastBlockIndex, tip, chain.SyncTolerance))
                summary.Error = AheadMessage(state.LastBlockIndex, tip);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            summary.RpcAvailable = false;
            summary.Error = ex.Message;
        }
        var changed = !Summaries.TryGetValue(chainId, out var previous) || previous.Available != summary.Available;
        Summaries[chainId] = summary;
        if (changed)
            events.Publish(new ChainNodeStateChanged { PluginId = context.PluginId, ChainId = chainId, Summary = summary });
    }

    /// <summary>What the pages show while the listener's position is past the node's newest block.</summary>
    internal static string AheadMessage(long position, long tip) =>
        $"The listener stands at block {position}, past the node's newest block, {tip}. Nothing is read until the node gets there: it is behind its chain, or the position was written while a node of another network was set.";
}
