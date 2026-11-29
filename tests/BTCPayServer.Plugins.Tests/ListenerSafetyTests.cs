using BTCPayServer.Client.Models;
using BTCPayServer.Logging;
using BTCPayServer.Plugins.Arc;
using BTCPayServer.Plugins.Avalanche;
using BTCPayServer.Plugins.BNBChain;
using BTCPayServer.Plugins.Chains;
using BTCPayServer.Plugins.Chains.Services;
using BTCPayServer.Plugins.Chains.Solana;
using BTCPayServer.Plugins.Flare;
using BTCPayServer.Plugins.IoTeX;
using BTCPayServer.Plugins.NEAR;
using BTCPayServer.Plugins.Neo;
using BTCPayServer.Plugins.Solana;
using BTCPayServer.Plugins.Tests.Host;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NBitcoin;
using NeoPaymentWatcher.Chains;
using NeoPaymentWatcher.Chains.Evm;
using NeoPaymentWatcher.Neo;
using Newtonsoft.Json;

namespace BTCPayServer.Plugins.Tests;

/// <summary>
/// What keeps a payment from being read wrong or booked on the wrong invoice: the listener reads a node only after
/// the node has said which network it is on; a checkpoint that stands past the chain's newest block is told apart
/// from a node that is behind; a node that answers and stands still is left for the chain's other node; an address
/// rests after a payment before another invoice takes it; and a payment is told from an older transfer by its
/// block first, and by the two clocks only with an allowance between them.
/// </summary>
public class ListenerSafetyTests
{
    static readonly IConfiguration Empty = new ConfigurationBuilder().Build();

    static IConfiguration Configuration(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    [Fact]
    public async Task A_node_is_read_only_after_it_has_said_which_network_it_is_on()
    {
        await using var node = new FakeNeoNode();
        var context = new ChainPluginContext<ListenerSafetyTests>(NeoChains.Definition(ChainName.Regtest, Configuration(("NEO_JSONRPC_URI", node.Url))));
        // The provider's cursor store is not touched by this check.
        using var events = new EventAggregator(new Logs());
        var rpc = new ChainRpcProvider<ListenerSafetyTests>(context, events, null!, NullLoggerFactory.Instance);

        // The node is asked, and its answer stands for a while: the listener takes a turn every second.
        var client = await rpc.GetVerifiedClientAsync("NEO", CancellationToken.None);
        Assert.Same(rpc.GetClient("NEO"), client);
        var asked = node.Requests;
        Assert.True(asked > 0);
        Assert.Same(client, await rpc.GetVerifiedClientAsync("NEO", CancellationToken.None));
        Assert.Equal(asked, node.Requests);

        // A node of another network: it answers with mainnet's number where the testnet's is expected.
        rpc.VerifyNetworkEvery = TimeSpan.Zero;
        node.NetworkMagic = 860833102;
        var refused = await Assert.ThrowsAsync<ChainNodeUnverifiedException>(() => rpc.GetVerifiedClientAsync("NEO", CancellationToken.None));
        Assert.Contains("860833102", refused.Message);
        // It stays refused, also once an answer would be kept again: a refusal is never kept.
        rpc.VerifyNetworkEvery = TimeSpan.FromMinutes(1);
        await Assert.ThrowsAsync<ChainNodeUnverifiedException>(() => rpc.GetVerifiedClientAsync("NEO", CancellationToken.None));
        // Corrected, it is read again.
        node.NetworkMagic = 894710606;
        Assert.Same(client, await rpc.GetVerifiedClientAsync("NEO", CancellationToken.None));

        // New node settings make a new client, and that one is asked afresh although the old answer is a moment old.
        asked = node.Requests;
        events.Publish(new ChainSettingsChanged { PluginId = context.PluginId });
        var renewed = await rpc.GetVerifiedClientAsync("NEO", CancellationToken.None);
        Assert.NotSame(client, renewed);
        Assert.True(node.Requests > asked);

        // A node that does not answer is not read either, and a throttling one is still known as such, so the listener backs off.
        rpc.VerifyNetworkEvery = TimeSpan.Zero;
        node.Throttle = true;
        var throttled = await Assert.ThrowsAsync<ChainNodeUnverifiedException>(() => rpc.GetVerifiedClientAsync("NEO", CancellationToken.None));
        Assert.True(ChainListener<NeoPlugin>.IsRateLimit(throttled));
    }

    [Fact]
    public void A_checkpoint_is_in_step_within_ten_minutes_of_blocks_on_either_side_of_the_newest_block()
    {
        var n3 = NeoChains.NeoN3(mainnet: true);
        // Ten minutes of blocks at each chain's pace, and the blocks the listener stays behind on purpose.
        Assert.Equal(200, n3.SyncTolerance);
        Assert.Equal(200, NeoChains.NeoN3(mainnet: false).SyncTolerance);
        Assert.Equal(66, NeoChains.NeoX(mainnet: true).SyncTolerance);
        Assert.Equal(120, NeoChains.NeoX(mainnet: false).SyncTolerance);
        Assert.Equal(1339, BNBChains.SmartChain(mainnet: true).SyncTolerance);

        Assert.True(ChainPosition.InStep(1000, 1000, 200));
        Assert.True(ChainPosition.InStep(800, 1000, 200));
        Assert.False(ChainPosition.InStep(799, 1000, 200));     // catching up
        Assert.True(ChainPosition.InStep(1200, 1000, 200));     // this node is a little behind the one read before
        Assert.False(ChainPosition.InStep(1201, 1000, 200));
        Assert.False(ChainPosition.IsAhead(1200, 1000, 200));
        Assert.True(ChainPosition.IsAhead(1201, 1000, 200));
        Assert.False(ChainPosition.IsAhead(799, 1000, 200));

        // The case this is for: a mainnet server that followed a testnet node for a while. The testnet is millions of
        // blocks higher (29 November 2026), and mainnet would take months to get there.
        Assert.True(ChainPosition.IsAhead(21_438_665, 15_297_064, n3.SyncTolerance));
        Assert.False(ChainPosition.InStep(21_438_665, 15_297_064, n3.SyncTolerance));
    }

    [Fact]
    public void A_node_is_up_to_date_when_its_newest_block_was_made_about_now()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_796_000_000);
        Assert.True(ChainPosition.IsCurrent(now.AddSeconds(-3).ToUnixTimeMilliseconds(), now));
        Assert.True(ChainPosition.IsCurrent(now.AddMinutes(-4).ToUnixTimeMilliseconds(), now));
        Assert.True(ChainPosition.IsCurrent(now.AddMinutes(4).ToUnixTimeMilliseconds(), now));      // the server's clock is behind the chain's
        // A node that is catching up with its chain, or has stopped, shows an old block: the listener waits for it
        // and does not take its height for the chain's.
        Assert.False(ChainPosition.IsCurrent(now.AddMinutes(-6).ToUnixTimeMilliseconds(), now));
        Assert.False(ChainPosition.IsCurrent(now.AddDays(-30).ToUnixTimeMilliseconds(), now));
        Assert.False(ChainPosition.IsCurrent(now.AddMinutes(6).ToUnixTimeMilliseconds(), now));
        // Nothing is assumed about a block whose time is not known, or is no time at all.
        Assert.False(ChainPosition.IsCurrent(null, now));
        Assert.False(ChainPosition.IsCurrent(0, now));
        Assert.False(ChainPosition.IsCurrent(long.MaxValue, now));
        // The test of being up to date is stricter than the tolerance in blocks is wide.
        Assert.True(ChainPosition.CurrentWithin < TimeSpan.FromMinutes(10));
    }

    [Fact]
    public async Task A_client_tells_the_time_of_a_block_where_one_call_gives_it()
    {
        await using var neo = new FakeNeoNode();
        IChainClient n3 = new NeoChainClient(NeoChains.NeoN3(mainnet: false).ToChainProfile() with { RpcUrls = [neo.Url] }, NullLogger<NeoChainClient>.Instance);
        var n3Time = await n3.GetBlockTimeAsync(await n3.GetTipAsync(CancellationToken.None), CancellationToken.None);
        Assert.True(ChainPosition.IsCurrent(n3Time, DateTimeOffset.UtcNow));

        await using var evm = new FakeEvmNode(chainId: 12227332);
        IChainClient neox = new EvmChainClient(NeoChains.NeoX(mainnet: false).ToChainProfile() with { RpcUrls = [evm.Url] }, NullLogger<EvmChainClient>.Instance);
        var neoxTime = await neox.GetBlockTimeAsync(await neox.GetTipAsync(CancellationToken.None), CancellationToken.None);
        Assert.True(ChainPosition.IsCurrent(neoxTime, DateTimeOffset.UtcNow));
        // A block the node does not have is an error, not a time.
        await Assert.ThrowsAsync<InvalidOperationException>(() => neox.GetBlockTimeAsync(1_000_000, CancellationToken.None));

        // Solana's client reads no block by its number: it gives no time, the node is asked nothing, and its
        // checkpoint is never moved on the strength of a guess.
        var solanaChain = SolanaChains.Definition(ChainName.Regtest, Empty).Chains.Single();
        IChainClient solana = new SolanaChainClient(solanaChain.ToChainProfile() with { RpcUrls = ["http://127.0.0.1:1/"] }, NullLogger<SolanaChainClient>.Instance);
        Assert.Null(await solana.GetBlockTimeAsync(5, CancellationToken.None));
    }

    [Fact]
    public void An_address_rests_after_a_payment_before_another_invoice_takes_it()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_796_000_000);
        var rest = TimeSpan.FromMinutes(15);

        Assert.True(AddressAllocator.StillRests(now.AddSeconds(-5), rest, now));
        Assert.True(AddressAllocator.StillRests(now.AddMinutes(-14), rest, now));
        Assert.False(AddressAllocator.StillRests(now.AddMinutes(-15), rest, now));
        Assert.False(AddressAllocator.StillRests(now.AddHours(-3), rest, now));
        // An invoice that never received anything, marked by hand: nobody is about to pay it twice.
        Assert.False(AddressAllocator.StillRests(null, rest, now));

        // Its store is not touched by this check.
        var allocator = new AddressAllocator(null!);
        Assert.Equal(rest, allocator.RestAfterPayment);
        Assert.Equal(AddressAllocator.ReuseGrace, allocator.RestAfterPayment);
    }

    [Fact]
    public void A_payment_is_in_a_block_made_after_the_invoice_took_its_address_and_not_much_older_than_the_invoice()
    {
        var created = DateTimeOffset.FromUnixTimeSeconds(1_796_000_000);
        var closes = created.AddHours(25);
        Assert.Equal(TimeSpan.FromMinutes(5), PaymentRecorder.ClockTolerance);

        // The invoice took its address when block 1000 was the newest. The customer paid half a minute later, on a
        // server whose clock is two minutes fast: the payment's block carries a time ninety seconds before the
        // invoice's. Told by the two clocks alone the payment was overlooked. It is in a later block, and the
        // clocks have five minutes of allowance: it counts.
        var early = created.AddSeconds(-90);
        Assert.False(PaymentRecorder.InPaymentWindow(InvoiceStatus.New, created, closes, early, byReference: false));
        Assert.True(PaymentRecorder.InPaymentWindow(InvoiceStatus.New, created, closes, early, byReference: false, mark: (1000, 1001)));
        Assert.True(PaymentRecorder.InPaymentWindow(InvoiceStatus.New, created, closes, created - PaymentRecorder.ClockTolerance, byReference: false, mark: (1000, 1001)));

        // The allowance alone would let in what the address received in the minutes before the invoice took it: the
        // payment of an invoice its store marked by hand, a transfer that was nobody's. The server knew the block
        // of such a transfer already, block 1000 or one before it, so it is not this invoice's payment.
        var minutesBefore = created.AddMinutes(-3);
        Assert.False(PaymentRecorder.InPaymentWindow(InvoiceStatus.New, created, closes, minutesBefore, byReference: false, mark: (1000, 1000)));
        Assert.False(PaymentRecorder.InPaymentWindow(InvoiceStatus.New, created, closes, minutesBefore, byReference: false, mark: (1000, 400)));
        // The same on a server whose clock is ten minutes slow, where the older transfer's time is after the
        // invoice's: told by the clocks alone it was taken for the payment.
        var after = created.AddMinutes(10);
        Assert.True(PaymentRecorder.InPaymentWindow(InvoiceStatus.New, created, closes, after, byReference: false));
        Assert.False(PaymentRecorder.InPaymentWindow(InvoiceStatus.New, created, closes, after, byReference: false, mark: (1000, 1000)));

        // The mark is as good as the server's view of the chain was. Behind a node that had stopped following its
        // chain at block 400 the mark is 400, and whatever came since is in a later block. There the time holds: a
        // transfer more than five minutes older than the invoice is not its payment, and the invoice's own is.
        Assert.False(PaymentRecorder.InPaymentWindow(InvoiceStatus.New, created, closes, created.AddMinutes(-10), byReference: false, mark: (400, 700)));
        Assert.False(PaymentRecorder.InPaymentWindow(InvoiceStatus.New, created, closes, created - PaymentRecorder.ClockTolerance - TimeSpan.FromSeconds(1), byReference: false, mark: (400, 700)));
        Assert.True(PaymentRecorder.InPaymentWindow(InvoiceStatus.New, created, closes, created.AddMinutes(1), byReference: false, mark: (400, 705)));

        // The first block of a chain counts for an invoice that took its address before any block was final.
        Assert.True(PaymentRecorder.InPaymentWindow(InvoiceStatus.New, created, closes, created, byReference: false, mark: (-1, 0)));

        // A claim made before the mark was stored has none, and is matched as it was made: by time, to the second,
        // without an allowance. A block's time has no fraction of a second on most chains, so a block of the
        // invoice's own second counts.
        Assert.True(PaymentRecorder.InPaymentWindow(InvoiceStatus.New, created, closes, created, byReference: false));
        Assert.True(PaymentRecorder.InPaymentWindow(InvoiceStatus.New, created.AddMilliseconds(700), closes, created, byReference: false));
        Assert.False(PaymentRecorder.InPaymentWindow(InvoiceStatus.New, created, closes, created.AddSeconds(-1), byReference: false));

        // A reference names its invoice: whichever block, whatever the clocks say.
        Assert.True(PaymentRecorder.InPaymentWindow(InvoiceStatus.New, created, closes, created.AddHours(-3), byReference: true, mark: (1000, 5)));

        // The log says why a transfer to an address an invoice holds was left out.
        Assert.Contains("before the invoice took the address, when block 1000 was the newest", PaymentRecorder.WhyNot(InvoiceStatus.New, closes, minutesBefore, (1000, 1000)));
        Assert.Contains("more than 5 minutes older than the invoice", PaymentRecorder.WhyNot(InvoiceStatus.New, closes, created.AddMinutes(-10), (400, 700)));
        Assert.Equal("its block is older than the invoice", PaymentRecorder.WhyNot(InvoiceStatus.New, closes, created.AddSeconds(-1), null));
        Assert.Contains("Settled", PaymentRecorder.WhyNot(InvoiceStatus.Settled, closes, created.AddMinutes(1), (1000, 2000)));
        Assert.Contains("expired", PaymentRecorder.WhyNot(InvoiceStatus.Expired, closes, closes.AddMinutes(20), (1000, 2000)));

        // The other end of the window does not move, and a settled invoice takes nothing more.
        Assert.True(PaymentRecorder.InPaymentWindow(InvoiceStatus.Expired, created, closes, closes.AddMinutes(10), byReference: false, mark: (1000, 2000)));
        Assert.False(PaymentRecorder.InPaymentWindow(InvoiceStatus.Expired, created, closes, closes.AddMinutes(20), byReference: false, mark: (1000, 2000)));
        Assert.False(PaymentRecorder.InPaymentWindow(InvoiceStatus.Settled, created, closes, created.AddMinutes(1), byReference: false, mark: (1000, 2000)));
    }

    [Fact]
    public void An_address_is_marked_with_the_newest_block_that_was_there_when_it_was_taken()
    {
        var n3 = NeoChains.NeoN3(mainnet: true);            // a block is final when it exists
        var bsc = BNBChains.SmartChain(mainnet: true);      // the listener stays six blocks behind
        Assert.Equal(0, n3.FinalityBlocks);
        Assert.Equal(6, bsc.FinalityBlocks);

        // The listener is at the newest block: that block was there, the payment is in a later one.
        Assert.Equal(1000, AddressAllocator.NewestBlockBefore(n3, checkpoint: 1000, newestBlockSeen: 1000));
        // The listener is catching up, as after a restart: the blocks it has yet to read were there before the
        // invoice too. A transfer in one of them, to an address that has since changed hands, pays nothing.
        Assert.Equal(1000, AddressAllocator.NewestBlockBefore(n3, checkpoint: 900, newestBlockSeen: 1000));
        // The node asked last is two blocks behind the one the listener read: what was read was there.
        Assert.Equal(1000, AddressAllocator.NewestBlockBefore(n3, checkpoint: 1000, newestBlockSeen: 998));

        // On a chain that may still replace its newest blocks, a payment made now can land in a block of a number
        // that is taken already, down to the last block that is final; the mark stops there.
        Assert.Equal(994, AddressAllocator.NewestBlockBefore(bsc, checkpoint: 994, newestBlockSeen: 1000));
        Assert.Equal(994, AddressAllocator.NewestBlockBefore(bsc, checkpoint: 900, newestBlockSeen: 1000));
        Assert.Equal(996, AddressAllocator.NewestBlockBefore(bsc, checkpoint: 996, newestBlockSeen: 1000));

        // Further apart than a listener and its node are while invoices are offered, one of the two is wrong. A
        // mark that is too high would turn the customer's own payment away, so the lower one is taken.
        // A checkpoint that was written for another chain names blocks this chain does not have yet.
        Assert.Equal(15_297_064, AddressAllocator.NewestBlockBefore(n3, checkpoint: 21_438_665, newestBlockSeen: 15_297_064));
        // A node that is out of place for a moment, behind an address that was checked, and reports another chain's height.
        Assert.Equal(15_297_064, AddressAllocator.NewestBlockBefore(n3, checkpoint: 15_297_064, newestBlockSeen: 21_438_665));
        // A node far behind its chain, to which the client has just moved.
        Assert.Equal(400, AddressAllocator.NewestBlockBefore(n3, checkpoint: 1000, newestBlockSeen: 400));
        // A listener far behind a node that is up to date.
        Assert.Equal(700, AddressAllocator.NewestBlockBefore(n3, checkpoint: 700, newestBlockSeen: 1000));
        // At the edge of being in step the higher still counts.
        Assert.Equal(15_297_064 + n3.SyncTolerance, AddressAllocator.NewestBlockBefore(n3, checkpoint: 15_297_064 + n3.SyncTolerance, newestBlockSeen: 15_297_064));
        Assert.Equal(15_297_064, AddressAllocator.NewestBlockBefore(n3, checkpoint: 15_297_064 - n3.SyncTolerance, newestBlockSeen: 15_297_064));

        // One of the two alone is enough; with neither there is no mark, and the invoice is matched by its time.
        Assert.Equal(1000, AddressAllocator.NewestBlockBefore(n3, checkpoint: 1000, newestBlockSeen: null));
        Assert.Equal(1000, AddressAllocator.NewestBlockBefore(n3, checkpoint: null, newestBlockSeen: 1000));
        Assert.Equal(994, AddressAllocator.NewestBlockBefore(bsc, checkpoint: null, newestBlockSeen: 1000));
        Assert.Null(AddressAllocator.NewestBlockBefore(n3, checkpoint: null, newestBlockSeen: null));
        // A chain in its first blocks: nothing is final yet, and its first block counts.
        Assert.Equal(-3, AddressAllocator.NewestBlockBefore(bsc, checkpoint: null, newestBlockSeen: 3));

        // An invoice that already holds the address in another currency of the chain, as on a checkout that takes
        // its payment methods one by one: the customer has known the address since the first claim, so the earlier
        // mark counts for the second currency too. A first claim from before the mark was stored leaves none.
        Assert.Equal(1000, AddressAllocator.EarlierMark(1010, 1000));
        Assert.Equal(1000, AddressAllocator.EarlierMark(1000, 1010));
        Assert.Null(AddressAllocator.EarlierMark(1010, null));
        Assert.Null(AddressAllocator.EarlierMark(null, 1000));
    }

    [Fact]
    public void A_claim_keeps_its_mark_and_a_claim_from_before_is_read_without_one()
    {
        var created = DateTimeOffset.FromUnixTimeSeconds(1_796_000_000);
        var claim = new AddressAllocator.Claim("store", "invoice", "NQGp42c1jC2Uom7bpLRsMseSSNk2A6vx2x", "key", created, created.AddHours(24), AfterBlock: 15_297_064);
        var stored = JsonConvert.SerializeObject(claim);
        Assert.Contains("\"AfterBlock\":15297064", stored);
        // The sweep reads the end of the payment window from the stored value by this name.
        Assert.Contains("\"MonitoringExpiration\":", stored);
        Assert.Equal(claim, JsonConvert.DeserializeObject<AddressAllocator.Claim>(stored));

        // A claim as the versions before wrote it, for an invoice that is still open when the plugin is updated.
        var before = JsonConvert.DeserializeObject<AddressAllocator.Claim>(
            """{"StoreId":"store","InvoiceId":"older","Address":"NQGp42c1jC2Uom7bpLRsMseSSNk2A6vx2x","Key":"key","CreatedAt":"2026-11-29T07:00:00+00:00","MonitoringExpiration":"2026-11-30T07:15:00+00:00","Reference":null}""")!;
        Assert.Equal("older", before.InvoiceId);
        Assert.Null(before.AfterBlock);
        // A claim by reference carries none either: the reference names the invoice.
        Assert.Null(new AddressAllocator.Claim("store", "invoice", "wallet", "wallet#reference", created, created.AddHours(24), "reference").AfterBlock);
    }

    [Fact]
    public async Task A_client_turns_to_its_other_node_when_it_is_told_to()
    {
        await using var first = new FakeNeoNode(initialHeight: 100);
        await using var second = new FakeNeoNode(initialHeight: 250);
        var profile = NeoChains.NeoN3(mainnet: false).ToChainProfile();
        IChainClient client = new NeoChainClient(profile with { RpcUrls = [first.Url, second.Url] }, NullLogger<NeoChainClient>.Instance);

        // The first node answers every call, so no call fails and the client would stay with it for good.
        Assert.Equal(100u, await client.GetTipAsync(CancellationToken.None));
        Assert.True(client.UseAnotherNode());
        Assert.Equal(250u, await client.GetTipAsync(CancellationToken.None));
        Assert.Equal(250u, await client.GetTipAsync(CancellationToken.None));
        Assert.True(client.UseAnotherNode());
        Assert.Equal(100u, await client.GetTipAsync(CancellationToken.None));

        // A call that fails still moves on by itself, and the node that answered is asked first from then on.
        first.Throttle = true;
        Assert.Equal(250u, await client.GetTipAsync(CancellationToken.None));
        first.Throttle = false;
        var asked = first.Requests;
        Assert.Equal(250u, await client.GetTipAsync(CancellationToken.None));
        Assert.Equal(asked, first.Requests);

        // With one node there is nothing to turn to.
        IChainClient single = new NeoChainClient(profile with { RpcUrls = [first.Url] }, NullLogger<NeoChainClient>.Instance);
        Assert.False(single.UseAnotherNode());
        Assert.Equal(100u, await single.GetTipAsync(CancellationToken.None));

        // The same on an EVM chain.
        await using var evmFirst = new FakeEvmNode(chainId: 12227332, initialHeight: 40);
        await using var evmSecond = new FakeEvmNode(chainId: 12227332, initialHeight: 90);
        IChainClient neox = new EvmChainClient(NeoChains.NeoX(mainnet: false).ToChainProfile() with { RpcUrls = [evmFirst.Url, evmSecond.Url] }, NullLogger<EvmChainClient>.Instance);
        Assert.Equal(40u, await neox.GetTipAsync(CancellationToken.None));
        Assert.True(neox.UseAnotherNode());
        Assert.Equal(90u, await neox.GetTipAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_node_of_another_network_in_a_chains_list_is_never_read()
    {
        await using var first = new FakeNeoNode(initialHeight: 100);
        // The second node of the list is on another network: it answers with mainnet's number, and it stands higher.
        await using var second = new FakeNeoNode(initialHeight: 250) { NetworkMagic = 860833102 };
        var context = new ChainPluginContext<ListenerSafetyTests>(NeoChains.Definition(ChainName.Regtest, Empty));
        var neo = context.Chains.Single(chain => chain.Id == "NEO");
        context.Replace(neo with { JsonRpcUris = [first.Url, second.Url] });
        using var events = new EventAggregator(new Logs());
        var rpc = new ChainRpcProvider<ListenerSafetyTests>(context, events, null!, NullLoggerFactory.Instance);

        var client = await rpc.GetVerifiedClientAsync("NEO", CancellationToken.None);
        Assert.Equal(100u, await client.GetTipAsync(CancellationToken.None));

        // The listener turns to the next node, as it does when a node stands still. That node is asked which network
        // it is on before anything else, is refused, and the client is back at the first: the chain does not stall
        // on it, and nothing is read from it.
        Assert.True(rpc.UseAnotherNode("NEO"));
        var askedOfSecond = second.Requests;
        Assert.Same(client, await rpc.GetVerifiedClientAsync("NEO", CancellationToken.None));
        Assert.True(second.Requests > askedOfSecond);
        Assert.Equal(100u, await client.GetTipAsync(CancellationToken.None));

        // A call that fails on the first node does not move on to it either: the call fails, and it is not answered
        // from another network.
        first.Throttle = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetTipAsync(CancellationToken.None));
        first.Throttle = false;
        Assert.Equal(100u, await client.GetTipAsync(CancellationToken.None));

        // With that node alone the chain is refused, with the reason; a caller that did not ask first gets no answer from it either.
        context.Replace(neo with { JsonRpcUris = [second.Url] });
        events.Publish(new ChainSettingsChanged { PluginId = context.PluginId });
        var refused = await Assert.ThrowsAsync<ChainNodeUnverifiedException>(() => rpc.GetVerifiedClientAsync("NEO", CancellationToken.None));
        Assert.Contains("860833102", refused.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rpc.GetClient("NEO").GetTipAsync(CancellationToken.None));

        // A chain with one node stays with it, and what that node said stands.
        context.Replace(neo with { JsonRpcUris = [first.Url] });
        events.Publish(new ChainSettingsChanged { PluginId = context.PluginId });
        await rpc.GetVerifiedClientAsync("NEO", CancellationToken.None);
        var asked = first.Requests;
        Assert.False(rpc.UseAnotherNode("NEO"));
        await rpc.GetVerifiedClientAsync("NEO", CancellationToken.None);
        Assert.Equal(asked, first.Requests);

        // The newest block a node was seen to have: the last word stands, also a lower one.
        Assert.Null(rpc.NewestBlockSeen("NEO"));
        rpc.NoteNewestBlock("NEO", 120);
        Assert.Equal(120, rpc.NewestBlockSeen("NEO"));
        rpc.NoteNewestBlock("NEO", 119);
        Assert.Equal(119, rpc.NewestBlockSeen("NEO"));
        Assert.Null(rpc.NewestBlockSeen("NEOX"));
    }

    [Fact]
    public async Task An_evm_node_of_another_chain_in_the_list_is_passed_over()
    {
        await using var wrong = new FakeEvmNode(chainId: 47763, initialHeight: 90);     // Neo X mainnet, where the testnet is expected
        await using var right = new FakeEvmNode(chainId: 12227332, initialHeight: 40);
        IChainClient client = new EvmChainClient(NeoChains.NeoX(mainnet: false).ToChainProfile() with { RpcUrls = [wrong.Url, right.Url] }, NullLogger<EvmChainClient>.Instance);

        // The first node of the list answers, for another chain. It is asked which chain it is on before anything
        // else, so the newest block is the right node's, and the right node is the one asked from then on.
        Assert.Equal(40u, await client.GetTipAsync(CancellationToken.None));
        var askedOfWrong = wrong.Requests;
        Assert.Equal(40u, await client.GetTipAsync(CancellationToken.None));
        Assert.Equal(askedOfWrong, wrong.Requests);
        await client.VerifyNetworkAsync(CancellationToken.None);

        // Alone, it is refused with the reason.
        IChainClient alone = new EvmChainClient(NeoChains.NeoX(mainnet: false).ToChainProfile() with { RpcUrls = [wrong.Url] }, NullLogger<EvmChainClient>.Instance);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => alone.VerifyNetworkAsync(CancellationToken.None));
        Assert.Contains("47763", refused.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => alone.GetTipAsync(CancellationToken.None));
    }

    [Fact]
    public void A_throttle_is_told_by_its_status_and_not_by_digits_inside_another_number()
    {
        Assert.True(ChainListener<NeoPlugin>.IsRateLimit(new HttpRequestException("Response status code does not indicate success: 429 (Too Many Requests).")));
        Assert.True(ChainListener<NeoPlugin>.IsRateLimit(new HttpRequestException("The node said no.", null, System.Net.HttpStatusCode.TooManyRequests)));
        Assert.True(ChainListener<NeoPlugin>.IsRateLimit(new InvalidOperationException("No RPC endpoint answered its check: no answer",
            new HttpRequestException("Response status code does not indicate success: 429 ()."))));
        Assert.True(ChainListener<NeoPlugin>.IsRateLimit(new InvalidOperationException("RPC getblock failed with code 429: slow down")));
        Assert.True(ChainListener<NeoPlugin>.IsRateLimit(new InvalidOperationException("RPC eth_getLogs failed with code -32005: rate limit exceeded")));

        // The same digits inside a block number, a hash or a port are no status: the listener must not back off for
        // a throttle that is not one, least of all while it waits on a node that is behind its chain.
        Assert.False(ChainListener<NeoPlugin>.IsRateLimit(new InvalidOperationException("Block 14290117 is not available from the node yet.")));
        Assert.False(ChainListener<NeoPlugin>.IsRateLimit(new InvalidOperationException("Transaction 5Kd429xQ is not available from the node yet.")));
        Assert.False(ChainListener<NeoPlugin>.IsRateLimit(new HttpRequestException("Connection refused (127.0.0.1:14290)")));
        Assert.False(ChainListener<NeoPlugin>.IsRateLimit(new HttpRequestException("Server error", null, System.Net.HttpStatusCode.BadGateway)));
    }

    [Fact]
    public void A_node_whose_newest_block_stays_the_same_for_minutes_stands_still()
    {
        var watch = new ChainListener<NeoPlugin>.NodeWatch();
        var start = DateTimeOffset.FromUnixTimeSeconds(1_796_000_000);
        Assert.False(watch.StandsStill(1000, start));
        Assert.False(watch.StandsStill(1000, start.AddSeconds(119)));
        Assert.True(watch.StandsStill(1000, start.AddMinutes(2)));
        Assert.Equal(TimeSpan.FromMinutes(2), watch.Still(start.AddMinutes(2)));
        // It is said once, and again after the same while if nothing has changed: the node that was turned to stands still too.
        Assert.False(watch.StandsStill(1000, start.AddMinutes(3)));
        Assert.True(watch.StandsStill(1000, start.AddMinutes(4)));
        Assert.Equal(TimeSpan.FromMinutes(4), watch.Still(start.AddMinutes(4)));
        // A new block, or another node's newest block: the count starts again.
        Assert.False(watch.StandsStill(1001, start.AddMinutes(5)));
        Assert.False(watch.StandsStill(1001, start.AddMinutes(6)));
        Assert.True(watch.StandsStill(1001, start.AddMinutes(7)));
        Assert.False(watch.StandsStill(998, start.AddMinutes(8)));
        Assert.Equal(TimeSpan.Zero, watch.Still(start.AddMinutes(8)));

        // The log says it the first time and then once in ten minutes; a node that is behind its chain is another
        // matter and is said on its own count.
        Assert.True(watch.MaySayItStandsStill(start));
        Assert.False(watch.MaySayItStandsStill(start.AddMinutes(9)));
        Assert.True(watch.MaySayItIsBehind(start.AddMinutes(9)));
        Assert.False(watch.MaySayItIsBehind(start.AddMinutes(10)));
        Assert.True(watch.MaySayItStandsStill(start.AddMinutes(10)));

        // Minutes without a block mean a node that stands still only on a chain that makes a block within seconds:
        // every chain of this family does, with room to spare.
        foreach (var network in new[] { ChainName.Mainnet, ChainName.Testnet })
            foreach (var chain in Plugins(network).SelectMany(plugin => plugin.Chains))
                Assert.True(chain.BlockTimeSeconds * 10 <= ChainListener<NeoPlugin>.StandsStillAfter.TotalSeconds,
                    $"{chain.DisplayName} ({network}) makes a block every {chain.BlockTimeSeconds} s");
    }

    static ChainPluginDefinition[] Plugins(ChainName network) =>
    [
        NeoChains.Definition(network, Empty), BNBChains.Definition(network, Empty), NEARChains.Definition(network, Empty),
        SolanaChains.Definition(network, Empty), ArcChains.Definition(network, Empty), AvalancheChains.Definition(network, Empty),
        FlareChains.Definition(network, Empty), IoTeXChains.Definition(network, Empty),
    ];

    [Fact]
    public void No_built_in_node_is_reached_over_plain_http()
    {
        // What a node reports is taken as the truth about payments. Over plain HTTP anybody on the way could answer in its place.
        foreach (var network in new[] { ChainName.Mainnet, ChainName.Testnet, ChainName.Regtest })
        {
            foreach (var chain in Plugins(network).SelectMany(plugin => plugin.Chains))
            {
                Assert.NotEmpty(chain.JsonRpcUris);
                Assert.All(chain.JsonRpcUris, uri => Assert.True(uri.StartsWith("https://", StringComparison.Ordinal), $"{chain.DisplayName} ({network}) reads {uri}"));
            }
        }
    }
}
