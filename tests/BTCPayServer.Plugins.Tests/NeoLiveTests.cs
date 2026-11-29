using System.Numerics;
using System.Text.Json;
using BTCPayServer.Plugins.Chains;
using BTCPayServer.Plugins.Chains.Services;
using BTCPayServer.Plugins.Neo;
using BTCPayServer.Services.Rates;
using ExchangeSharp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NeoPaymentWatcher.Chains;
using NeoPaymentWatcher.Chains.Evm;
using NeoPaymentWatcher.Neo;
using NeoPaymentWatcher.Services;

namespace BTCPayServer.Plugins.Tests;

/// <summary>
/// The Neo plugin against the real world, read-only. Runs only with <c>NEO_LIVE=1</c>: it makes a few dozen calls to
/// the public Neo N3 and Neo X mainnet nodes and to the price feeds of Binance and Kraken, and depends on what they
/// say that day. The built-in tokens must carry the decimals their contracts report; a configured token must pass the
/// decimals check with the right decimals and fail it with wrong ones; real transfers of NEO, bNEO and a Neo X token
/// must be read with the amounts the chain records; and the default rate rules must find a price in the feeds
/// BTCPay Server itself reads.
/// </summary>
public class NeoLiveTests
{
    /// <summary>FLM, Flamingo's token on Neo N3: 8 decimals.</summary>
    const string Flm = "0xf0151f528127558851b39c2cd8aa47da7418ab28";
    /// <summary>A bridged USDT on Neo X, as its explorer lists it: 6 decimals.</summary>
    const string NeoXUsdt = "0x242D405a58F2358eC2810De195b31FbD0508bb18";
    const string Nothing = "0x1111111111111111111111111111111111111111";
    /// <summary>The address of the BurgerNEO contract: every bNEO that is minted sends it NEO, so it receives NEO most days.</summary>
    const string BurgerNeo = "NPmdLGJN47EddqYcxixdGMhtkr7Z5w4Aos";
    /// <summary>FlamingoBroker, a contract of the Flamingo exchange (0xec268e9c642b7d09d10fe658bcb1cc63c0895d4d): it receives bNEO most days.</summary>
    const string FlamingoBroker = "NSy3Gffa2X45rzEP8x5wwLBbukEUVCg4KE";

    static void OnlyLive()
    {
        if (Environment.GetEnvironmentVariable("NEO_LIVE") != "1")
            Assert.Skip("Set NEO_LIVE=1 to run the Neo plugin against the public mainnet nodes and price feeds.");
    }

    static IConfiguration Configuration(string key, string value) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();

    static async Task<TokenCheckState> Check(IChainClient client, ChainDefinition chain, string key, string setting)
    {
        var configured = ChainDefaults.ApplyConfiguration(chain, Configuration(key, setting));
        return (await TokenChecks.CheckAsync(client, configured, configured.PaymentMethods.Single(m => m.Configured), CancellationToken.None)).State;
    }

    [Fact]
    public async Task Neo_n3_reports_the_decimals_the_plugin_works_with()
    {
        OnlyLive();
        var chain = NeoChains.NeoN3(mainnet: true);
        var client = new NeoChainClient(chain.ToChainProfile(), NullLogger<NeoChainClient>.Instance);
        await client.VerifyNetworkAsync(CancellationToken.None);

        foreach (var method in chain.PaymentMethods)
        {
            var info = await client.GetTokenInfoAsync(method.TokenHash, CancellationToken.None);
            Assert.True(method.Decimals == info.Decimals, $"{method.Currency} is defined with {method.Decimals} decimals and its contract reports {info.Decimals}");
        }
        Assert.Equal("bNEO", (await client.GetTokenInfoAsync(NeoChains.MainnetBneo, CancellationToken.None)).Symbol);

        Assert.Equal(TokenCheckState.Verified, await Check(client, chain, "NEO_TOKENS", $"FLM:{Flm}:8"));
        Assert.Equal(TokenCheckState.Mismatch, await Check(client, chain, "NEO_TOKENS", $"FLM:{Flm}:6"));
        Assert.Equal(TokenCheckState.Unknown, await Check(client, chain, "NEO_TOKENS", $"GHOST:{Nothing}:8"));
    }

    [Fact]
    public async Task Neo_x_reports_the_decimals_of_a_configured_token()
    {
        OnlyLive();
        var chain = NeoChains.NeoX(mainnet: true);
        var client = new EvmChainClient(chain.ToChainProfile(), NullLogger<EvmChainClient>.Instance);
        await client.VerifyNetworkAsync(CancellationToken.None);

        Assert.Equal(TokenCheckState.Verified, await Check(client, chain, "NEOX_TOKENS", $"USDT:{NeoXUsdt}:6:USD"));
        Assert.Equal(TokenCheckState.Mismatch, await Check(client, chain, "NEOX_TOKENS", $"USDT:{NeoXUsdt}:18:USD"));
        Assert.Equal(TokenCheckState.Unknown, await Check(client, chain, "NEOX_TOKENS", $"GHOST:{Nothing}:6"));
    }

    [Theory]
    [InlineData(BurgerNeo, TokenRegistry.NeoHash, "NEO")]
    [InlineData(FlamingoBroker, NeoChains.MainnetBneo, "BNEO")]
    public async Task Real_transfers_on_neo_n3_are_read_with_the_amounts_the_chain_records(string receiver, string token, string currency)
    {
        OnlyLive();
        var chain = NeoChains.NeoN3(mainnet: true);
        var profile = chain.ToChainProfile();
        var method = chain.PaymentMethods.Single(m => m.Currency == currency);
        Assert.Equal(token, method.TokenHash);

        // What a node's own index of transfers lists as received by the address in the last two weeks, newest first.
        var rpc = new JsonRpcClient(profile.RpcUrls, NullLogger.Instance);
        var since = DateTimeOffset.UtcNow.AddDays(-14).ToUnixTimeMilliseconds();
        var listed = await rpc.CallAsync("getnep17transfers", [receiver, since], CancellationToken.None);
        var expected = listed.TryGetProperty("received", out var received) && received.ValueKind == JsonValueKind.Array
            ? received.EnumerateArray()
                .Where(t => t.GetProperty("assethash").GetString() == token && t.GetProperty("transferaddress").ValueKind == JsonValueKind.String)
                .Take(3).ToArray()
            : [];
        if (expected.Length == 0)
            Assert.Skip($"The node lists no {currency} transfer to {receiver} in the last two weeks.");

        // Each built-in node on its own reads them the same, the second one too: the listener turns to it when a
        // call to the first fails or the first stands still, and the two run different implementations of Neo.
        foreach (var url in chain.JsonRpcUris)
        {
            var client = Client(chain, url);
            Assert.True(client.TryCanonicalizeAddress(receiver, out _, out var key));
            foreach (var transfer in expected)
            {
                var txId = transfer.GetProperty("txhash").GetString();
                var amount = BigInteger.Parse(transfer.GetProperty("amount").GetString()!);
                var block = await client.ScanBlockAsync(transfer.GetProperty("blockindex").GetUInt32(), new HashSet<string> { key }, new HashSet<string> { token }, CancellationToken.None);
                // The node numbers the transfers of a transaction; the plugin numbers all its notifications, so the two
                // indexes differ in a swap. The transaction, the sender and the amount name the transfer.
                var sender = transfer.GetProperty("transferaddress").GetString();
                var read = block.Transfers.FirstOrDefault(t => t.TxId == txId && t.From == sender && t.Amount == amount);
                Assert.True(read is not null, $"{url} does not show the transfer of {amount} units in transaction {txId}");
                Assert.Equal((token, receiver), (read.TokenHash, read.To));
                // The amount an invoice would be credited with: whole NEO, or bNEO with 8 decimals.
                var credited = PaymentRecorder.ToDecimal(read.Amount, method.Decimals);
                Assert.True(credited > 0 && (method.Decimals > 0 || credited == decimal.Truncate(credited)), $"{credited} {currency} from {amount} units");
            }
        }
    }

    [Fact]
    public async Task A_real_token_transfer_on_neo_x_is_read_with_the_amount_the_chain_records()
    {
        OnlyLive();
        // Token transfers are rare on Neo X, so the test names one: 8 USDT in block 8,080,106 on 22 October 2026.
        const string receiver = "0xf20aeb7da4b3ba3ad32a3027482304a661299558";
        var chain = ChainDefaults.ApplyConfiguration(NeoChains.NeoX(mainnet: true), Configuration("NEOX_TOKENS", $"USDT:{NeoXUsdt}:6:USD"));
        var client = new EvmChainClient(chain.ToChainProfile(), NullLogger<EvmChainClient>.Instance);

        var block = await client.ScanBlockAsync(8_080_106, new HashSet<string> { receiver }, chain.TokenHashes(), CancellationToken.None);

        var transfer = Assert.Single(block.Transfers, t => t.TxId == "0xcfc3f5146deb71a29d275c0953bc821630c765c37aa134f64d4a904114a4cee7");
        var method = chain.FindByToken(transfer.TokenHash);
        Assert.Equal(("USDT", receiver), (method?.Currency, transfer.To));
        Assert.Equal(8m, PaymentRecorder.ToDecimal(transfer.Amount, method!.Decimals));
    }

    static IChainClient Client(ChainDefinition chain, string url) => chain.IsEvm
        ? new EvmChainClient(chain.ToChainProfile() with { RpcUrls = [url] }, NullLogger<EvmChainClient>.Instance)
        : new NeoChainClient(chain.ToChainProfile() with { RpcUrls = [url] }, NullLogger<NeoChainClient>.Instance);

    static ChainDefinition[] BuiltInChains() => [NeoChains.NeoN3(mainnet: true), NeoChains.NeoN3(mainnet: false), NeoChains.NeoX(mainnet: true), NeoChains.NeoX(mainnet: false)];

    [Fact]
    public async Task Every_built_in_node_answers_what_the_listener_asks_of_it()
    {
        OnlyLive();
        // Each node on its own, the second ones too: the listener turns to them when a call to the first fails.
        foreach (var chain in BuiltInChains())
        {
            foreach (var url in chain.JsonRpcUris)
            {
                var name = $"{chain.DisplayName} {chain.NetworkLabel}, {url}";
                Assert.True(url.StartsWith("https://", StringComparison.Ordinal), $"{name} is not reached over TLS");
                var client = Client(chain, url);
                // The node says which network it is on, and it is the chain's.
                await client.VerifyNetworkAsync(CancellationToken.None);
                var tip = await client.GetTipAsync(CancellationToken.None);
                // Its newest block was made about now, which is how the listener knows a node that is up to date.
                var newest = await client.GetBlockTimeAsync(tip, CancellationToken.None);
                Assert.True(ChainPosition.IsCurrent(newest, DateTimeOffset.UtcNow), $"{name}: the newest block's time is {newest}");
                // The read the listener makes of every block: on Neo N3 the block and the application log of each of
                // its transactions, on Neo X the block with its transactions.
                var block = await client.ScanBlockAsync(tip - 1, new HashSet<string>(), chain.TokenHashes(), CancellationToken.None);
                Assert.Equal(tip - 1, block.Index);
                Assert.Empty(block.Transfers);
            }
        }
    }

    [Fact]
    public async Task The_chains_make_blocks_at_about_the_pace_their_definitions_name()
    {
        OnlyLive();
        // The pace turns "ten minutes behind" into a number of blocks (ChainDefinition.SyncTolerance). It has changed
        // before: Neo N3 made a block every fifteen seconds once and makes one every three now.
        const int span = 400;
        foreach (var chain in BuiltInChains())
        {
            var client = Client(chain, chain.JsonRpcUris[0]);
            var tip = await client.GetTipAsync(CancellationToken.None);
            var newest = await client.GetBlockTimeAsync(tip, CancellationToken.None);
            var older = await client.GetBlockTimeAsync(tip - span, CancellationToken.None);
            Assert.NotNull(newest);
            Assert.NotNull(older);
            var seconds = (newest.Value - older.Value) / 1000.0 / span;
            Assert.True(seconds / chain.BlockTimeSeconds is > 0.5 and < 2,
                $"{chain.DisplayName} {chain.NetworkLabel} makes a block every {seconds:0.00} s; its definition says {chain.BlockTimeSeconds} s");
        }
    }

    [Fact]
    public async Task The_feeds_btcpay_server_reads_price_gas_and_neo_by_the_default_rules()
    {
        OnlyLive();
        // BTCPay Server's own readers of Binance and Kraken, as a store's rate fetch uses them.
        using var http = new HttpClient();
        var binance = await new ExchangeSharpRateProvider<ExchangeBinanceAPI>(http).GetRatesAsync(CancellationToken.None);
        var kraken = await new KrakenExchangeRateProvider(new SingleClientFactory(http)).GetRatesAsync(CancellationToken.None);
        var quoted = binance.Select(r => ("binance", r.CurrencyPair.ToString(), r.BidAsk.Bid))
            .Concat(kraken.Select(r => ("kraken", r.CurrencyPair.ToString(), r.BidAsk.Bid))).ToArray();

        // The pairs the rules ask for are quoted.
        Assert.Contains(binance, r => r.CurrencyPair.ToString() == "GAS_USDT");
        Assert.Contains(binance, r => r.CurrencyPair.ToString() == "NEO_USDT");
        Assert.Contains(kraken, r => r.CurrencyPair.ToString() == "USDT_USD");
        Assert.Contains(kraken, r => r.CurrencyPair.ToString() == "BTC_USD");
        Assert.Contains(kraken, r => r.CurrencyPair.ToString() == "BTC_EUR");
        // Kraken's reader quotes no fiat currency in another, which is why every currency but the dollar goes through bitcoin.
        Assert.DoesNotContain(kraken, r => r.CurrencyPair.ToString() is "USD_EUR" or "EUR_USD");

        string[] rules = [.. NeoChains.GasRateRules, .. NeoChains.NeoRateRules, .. NeoChains.BneoRateRules];
        foreach (var currency in new[] { "GAS", "NEO", "BNEO" })
        {
            var dollars = RateRuleCheck.Evaluate(rules, $"{currency}_USD", quoted);
            var euros = RateRuleCheck.Evaluate(rules, $"{currency}_EUR", quoted);
            var euroStore = RateRuleCheck.EvaluateWith("kraken", rules, $"{currency}_EUR", quoted);
            Assert.InRange(dollars, 0.01m, 10_000m);
            // The euro price is the dollar price at the day's euro rate, which has stayed between 0.5 and 1.5 for decades.
            Assert.InRange(euros / dollars, 0.5m, 1.5m);
            Assert.Equal(euros, euroStore);
        }
        Assert.Equal(RateRuleCheck.Evaluate(rules, "NEO_USD", quoted), RateRuleCheck.Evaluate(rules, "BNEO_USD", quoted));
    }

    sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
