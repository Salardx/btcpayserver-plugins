using BTCPayServer.Data;
using BTCPayServer.Plugins.Chains;
using BTCPayServer.Plugins.Chains.Payments;
using BTCPayServer.Plugins.Chains.Services;
using BTCPayServer.Plugins.Neo;
using BTCPayServer.Plugins.Tests.Host;
using BTCPayServer.Rating;
using BTCPayServer.Services.Invoices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NBitcoin;
using NeoPaymentWatcher.Chains;
using NeoPaymentWatcher.Neo;
using NeoPaymentWatcher.Services;

namespace BTCPayServer.Plugins.Tests;

public class NeoTests
{
    static readonly IConfiguration Empty = new ConfigurationBuilder().Build();

    const string Shop = "NWf1NLqnUEe55eq4TW3V1DwUhhhzJfrDTe";
    const string Customer = "NQGp42c1jC2Uom7bpLRsMseSSNk2A6vx2x";

    static readonly ChainDefinition N3 = NeoChains.NeoN3(mainnet: true);

    static PaymentMethodDefinition Method(ChainDefinition chain, string currency) => chain.PaymentMethods.Single(m => m.Currency == currency);

    [Fact]
    public void Mainnet_and_testnet_definitions_describe_both_chains()
    {
        var mainnet = NeoChains.Definition(ChainName.Mainnet, Empty);
        var testnet = NeoChains.Definition(ChainName.Regtest, Empty);

        Assert.Equal("Neo", mainnet.Id);
        Assert.Equal(NeoPlugin.PluginNavKey, mainnet.NavKey);
        Assert.Equal(["NEO", "NEOX"], mainnet.Chains.Select(c => c.Id));
        Assert.Equal(["GAS-NEO", "NEO-NEO", "BNEO-NEO", "GAS-NEOX"], mainnet.Chains.SelectMany(c => c.PaymentMethods.Select(m => c.PaymentMethodId(m).ToString())));
        // NeoBurger's registry names no testnet contract, so bNEO is offered there only when NEO_BNEO_CONTRACT names one.
        Assert.Equal(["GAS-NEO", "NEO-NEO", "GAS-NEOX"], testnet.Chains.SelectMany(c => c.PaymentMethods.Select(m => c.PaymentMethodId(m).ToString())));
        Assert.Equal(860833102u, mainnet.Chains[0].NetworkMagic);
        Assert.Equal(47763, mainnet.Chains[1].ChainId);
        Assert.Equal(894710606u, testnet.Chains[0].NetworkMagic);
        Assert.Equal(12227332, testnet.Chains[1].ChainId);
        Assert.All(mainnet.Chains, chain => Assert.Equal(0, chain.FinalityBlocks));
        Assert.All(mainnet.Chains, chain => Assert.StartsWith("data:image/svg+xml;base64,", chain.CryptoImagePath));
        Assert.All(testnet.Chains.SelectMany(c => c.PaymentMethods), method => Assert.Contains("(testnet)", method.DisplayName));
        Assert.All(mainnet.Chains.SelectMany(c => c.PaymentMethods), method => Assert.False(method.Configured));
    }

    [Fact]
    public void Neo_is_counted_in_whole_units_and_bneo_with_eight_decimals()
    {
        var neo = Method(N3, "NEO");
        Assert.Equal(TokenRegistry.NeoHash, neo.TokenHash);
        Assert.Equal((0, 0), (neo.Decimals, neo.Divisibility));
        Assert.Equal("NEO on Neo N3", neo.DisplayName);

        var bneo = Method(N3, "BNEO");
        Assert.Equal("0x48c40d4666f93408be1bef038b6722404d9a4c2a", bneo.TokenHash);
        Assert.Equal((8, 8), (bneo.Decimals, bneo.Divisibility));
        Assert.Equal("bNEO on Neo N3", bneo.DisplayName);

        // A transfer of 3 NEO is the integer 3 on chain, and 3 in the invoice.
        Assert.Equal(3m, PaymentRecorder.ToDecimal(3, neo.Decimals));
        Assert.Equal(3, ChainPaymentLinkExtension.ToBaseUnits(3m, neo.Decimals));
        Assert.Equal(1.5m, PaymentRecorder.ToDecimal(150_000_000, bneo.Decimals));
    }

    [Fact]
    public void A_testnet_operator_can_name_a_bneo_contract()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["NEO_BNEO_CONTRACT"] = "ABCDEF0123456789ABCDEF0123456789ABCDEF01" })
            .Build();

        var n3 = NeoChains.Definition(ChainName.Testnet, configuration).Chains[0];

        Assert.Equal(["GAS-NEO", "NEO-NEO", "BNEO-NEO"], n3.PaymentMethods.Select(m => n3.PaymentMethodId(m).ToString()));
        Assert.Equal("0xabcdef0123456789abcdef0123456789abcdef01", Method(n3, "BNEO").TokenHash);
        Assert.Equal("bNEO on Neo N3 (testnet)", Method(n3, "BNEO").DisplayName);
        // The plugin's authors never read this contract: its decimals are confirmed on chain before bNEO is used with it.
        Assert.Equal("NEO_BNEO_CONTRACT", Method(n3, "BNEO").ConfiguredBy);
    }

    [Fact]
    public void Chain_profiles_carry_what_the_clients_need()
    {
        var n3 = N3.ToChainProfile();
        var neox = NeoChains.NeoX(mainnet: true).ToChainProfile();

        Assert.Equal(ChainProfile.NeoN3, n3.Kind);
        Assert.Equal("860833102", n3.NetworkKey);
        Assert.Equal("https://dora.coz.io/transaction/neo3/mainnet/0xabc", n3.ExplorerUrl("0xabc"));
        Assert.Equal(0, n3.Confirmations);
        Assert.True(neox.IsEvm);
        Assert.Equal("evm:47763", neox.NetworkKey);
        Assert.Equal(18, neox.NativeDecimals);
    }

    [Fact]
    public void An_environment_variable_replaces_the_default_nodes()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["NEOX_JSONRPC_URI"] = "https://rpc.example/neox" })
            .Build();

        var definition = NeoChains.Definition(ChainName.Mainnet, configuration);

        Assert.Equal(["https://rpc.example/neox"], definition.Chains.Single(c => c.Id == "NEOX").JsonRpcUris);
        Assert.Equal(2, definition.Chains.Single(c => c.Id == "NEO").JsonRpcUris.Length);
    }

    /// <summary>What the real sources quote: Binance the USDT pairs, Kraken the dollar rate of USDT and bitcoin in dollars and euros.</summary>
    static readonly (string Exchange, string Pair, decimal Rate)[] Quoted =
    [
        ("binance", "GAS_USDT", 0.935m), ("binance", "NEO_USDT", 1.495m),
        ("kraken", "USDT_USD", 1m), ("kraken", "BTC_USD", 50_000m), ("kraken", "BTC_EUR", 45_000m),
        ("bitbank", "BTC_JPY", 7_500_000m), ("btcturk", "BTC_TRY", 2_000_000m),
    ];

    [Fact]
    public void Gas_and_neo_are_priced_from_binances_usdt_pairs_in_any_currency_a_store_prices_bitcoin_in()
    {
        // In dollars and in USDT directly; in bitcoin at Kraken's BTC/USD.
        Assert.Equal(0.935m, RateRuleCheck.Evaluate(NeoChains.GasRateRules, "GAS_USD", Quoted));
        Assert.Equal(0.935m, RateRuleCheck.Evaluate(NeoChains.GasRateRules, "GAS_USDT", Quoted));
        Assert.Equal(0.0000187m, RateRuleCheck.Evaluate(NeoChains.GasRateRules, "GAS_BTC", Quoted));
        Assert.Equal(1.495m, RateRuleCheck.Evaluate(NeoChains.NeoRateRules, "NEO_USD", Quoted));
        Assert.Equal(1.495m, RateRuleCheck.Evaluate(NeoChains.NeoRateRules, "NEO_USDT", Quoted));
        Assert.Equal(0.0000299m, RateRuleCheck.Evaluate(NeoChains.NeoRateRules, "NEO_BTC", Quoted));
        Assert.Equal(0.934065m, RateRuleCheck.Evaluate(NeoChains.GasRateRules, "GAS_USD", ("binance", "GAS_USDT", 0.935m), ("kraken", "USDT_USD", 0.999m)));

        // Any other currency through bitcoin, at the source the store has for that currency: a store that kept the
        // recommended sources (Kraken for euros, bitbank for yen, BtcTurk for lira), and one that chose a single source.
        Assert.Equal(0.8415m, RateRuleCheck.Evaluate(NeoChains.GasRateRules, "GAS_EUR", Quoted));
        Assert.Equal(1.3455m, RateRuleCheck.Evaluate(NeoChains.NeoRateRules, "NEO_EUR", Quoted));
        Assert.Equal(140.25m, RateRuleCheck.Evaluate(NeoChains.GasRateRules, "GAS_JPY", Quoted));
        Assert.Equal(37.4m, RateRuleCheck.Evaluate(NeoChains.GasRateRules, "GAS_TRY", Quoted));
        Assert.Equal(0.8415m, RateRuleCheck.EvaluateWith("kraken", NeoChains.GasRateRules, "GAS_EUR", Quoted));
        Assert.Equal(0.935m, RateRuleCheck.EvaluateWith("kraken", NeoChains.GasRateRules, "GAS_USD", Quoted));
        Assert.Equal(224.25m, RateRuleCheck.EvaluateWith("bitbank", NeoChains.NeoRateRules, "NEO_JPY", Quoted));
        Assert.Equal(59.8m, RateRuleCheck.EvaluateWith("btcturk", NeoChains.NeoRateRules, "NEO_TRY", Quoted));
    }

    [Fact]
    public void Bneo_is_priced_as_neo_and_one_for_one_in_neo()
    {
        string[] rules = [.. NeoChains.NeoRateRules, .. NeoChains.BneoRateRules];

        Assert.Equal(1.495m, RateRuleCheck.Evaluate(rules, "BNEO_USD", Quoted));
        Assert.Equal(1.495m, RateRuleCheck.Evaluate(rules, "BNEO_USDT", Quoted));
        Assert.Equal(1.3455m, RateRuleCheck.Evaluate(rules, "BNEO_EUR", Quoted));
        Assert.Equal(1.3455m, RateRuleCheck.EvaluateWith("kraken", rules, "BNEO_EUR", Quoted));
        // An invoice in NEO paid in bNEO needs no market: exactly one for one, with no rate at all supplied.
        Assert.Equal(1m, RateRuleCheck.Evaluate(rules, "BNEO_NEO"));
    }

    [Fact]
    public void The_two_routes_these_rules_replace_find_no_price()
    {
        // Through GAS/BTC, as the rules went until Binance stopped that pair on 19 November 2026: nothing quotes it now.
        string[] throughGasBtc = ["GAS_BTC = binance(GAS_BTC)", "GAS_USDT = binance(GAS_USDT)", "GAS_X = GAS_BTC * BTC_X"];
        Assert.False(RateRuleCheck.Finds(null, throughGasBtc, "GAS_USD", Quoted));
        Assert.False(RateRuleCheck.Finds(null, throughGasBtc, "GAS_EUR", Quoted));

        // Through the dollar: no source quotes the dollar in euros, so only dollar invoices would find a price.
        string[] throughTheDollar = ["GAS_USD = binance(GAS_USDT) * kraken(USDT_USD)", "GAS_X = GAS_USD * USD_X"];
        Assert.True(RateRuleCheck.Finds(null, throughTheDollar, "GAS_USD", Quoted));
        Assert.False(RateRuleCheck.Finds(null, throughTheDollar, "GAS_EUR", Quoted));
        Assert.False(RateRuleCheck.Finds("kraken", throughTheDollar, "GAS_EUR", Quoted));
    }

    [Fact]
    public void Payment_links_name_neo_and_gas_by_word_and_a_token_by_its_bare_script_hash()
    {
        Assert.Equal($"neo:{Shop}?asset=neo&amount=3",
            ChainPaymentLinkExtension.Build(N3, Method(N3, "NEO"), Shop, 3m, PaymentLinkFormat.Standard));
        Assert.Equal($"neo:{Shop}?asset=gas&amount=1.5",
            ChainPaymentLinkExtension.Build(N3, Method(N3, "GAS"), Shop, 1.5m, PaymentLinkFormat.Standard));
        // NEP-9 writes a token's script hash without "0x"; neon-js takes exactly 40 hex digits.
        Assert.Equal($"neo:{Shop}?asset=48c40d4666f93408be1bef038b6722404d9a4c2a&amount=1.5",
            ChainPaymentLinkExtension.Build(N3, Method(N3, "BNEO"), Shop, 1.5m, PaymentLinkFormat.Standard));
        Assert.Equal(Shop, ChainPaymentLinkExtension.Build(N3, Method(N3, "BNEO"), Shop, 1.5m, PaymentLinkFormat.AddressOnly));
    }

    [Fact]
    public void An_invoice_asks_for_whole_neo_rounded_up_and_paying_that_is_not_an_overpayment()
    {
        var method = Method(N3, "NEO");
        var pmi = N3.PaymentMethodId(method);
        var invoice = new InvoiceEntity { Currency = "USD", Price = 10m };
        invoice.AddRate(new CurrencyPair("NEO", "USD"), 4.2m);
        // What the handler puts on the prompt: the currency and how far it divides.
        invoice.SetPaymentPrompt(pmi, new PaymentPrompt { Currency = method.Currency, Divisibility = method.Divisibility });
        invoice.UpdateTotals();

        // 10 USD at 4.20 USD a NEO is 2.38 NEO: BTCPay Server asks for 3.
        var due = invoice.GetPaymentPrompts().Single().Calculate();
        Assert.Equal(3m, due.TotalDue);
        Assert.Equal(3m, due.Due);

#pragma warning disable CS0618 // Outside the invoice repository, payments reach an invoice only through this member.
        // Two NEO are 8.40 USD: the invoice stays underpaid and asks for one more.
        invoice.Payments = [new PaymentEntity { PaymentMethodId = pmi, Currency = "NEO", Value = 2m, Status = PaymentStatus.Settled }];
        invoice.UpdateTotals();
        Assert.True(invoice.IsUnderPaid);
        Assert.Equal(1m, invoice.GetPaymentPrompts().Single().Calculate().Due);

        // Three NEO are 12.60 USD. The 2.60 over the price come from the rounding, and BTCPay Server books them as
        // dust of the payment method: the invoice is paid exactly, not overpaid.
        invoice.Payments = [new PaymentEntity { PaymentMethodId = pmi, Currency = "NEO", Value = 3m, Status = PaymentStatus.Settled }];
#pragma warning restore CS0618
        invoice.UpdateTotals();
        Assert.False(invoice.IsUnderPaid);
        Assert.False(invoice.IsOverPaid);
        Assert.Equal(0m, invoice.NetDue);
        Assert.Equal(2.6m, invoice.Dust);
        Assert.Equal(0m, invoice.GetPaymentPrompts().Single().Calculate().Due);
    }

    [Fact]
    public async Task The_listener_reads_neo_and_bneo_transfers_from_a_block()
    {
        await using var node = new FakeNeoNode();
        var client = new NeoChainClient(NeoChains.NeoN3(mainnet: false).ToChainProfile() with { RpcUrls = [node.Url] }, NullLogger<NeoChainClient>.Instance);
        Assert.True(client.TryCanonicalizeAddress(Shop, out _, out var shopKey));
        var watched = new HashSet<string> { shopKey };
        var tokens = new HashSet<string> { TokenRegistry.NeoHash, NeoChains.MainnetBneo };

        var neoBlock = node.AddBlock(out var neoTx, Customer, Shop, 3, contract: TokenRegistry.NeoHash);
        var bneoBlock = node.AddBlock(out var bneoTx, Customer, Shop, 150_000_000, contract: NeoChains.MainnetBneo);
        // GAS reaches the same address in the next block; no open invoice asks for GAS, so it is not read.
        var gasBlock = node.AddBlock(Customer, Shop, 500_000_000);

        var neo = Assert.Single((await client.ScanBlockAsync((uint)neoBlock, watched, tokens, CancellationToken.None)).Transfers);
        Assert.Equal((neoTx, TokenRegistry.NeoHash, Shop), (neo.TxId, neo.TokenHash, neo.To));
        Assert.Equal("NEO", N3.FindByToken(neo.TokenHash)?.Currency);
        Assert.Equal(3m, PaymentRecorder.ToDecimal(neo.Amount, 0));

        var bneo = Assert.Single((await client.ScanBlockAsync((uint)bneoBlock, watched, tokens, CancellationToken.None)).Transfers);
        Assert.Equal((bneoTx, NeoChains.MainnetBneo), (bneo.TxId, bneo.TokenHash));
        Assert.Equal("BNEO", N3.FindByToken(bneo.TokenHash)?.Currency);
        Assert.Equal(1.5m, PaymentRecorder.ToDecimal(bneo.Amount, 8));

        Assert.Empty((await client.ScanBlockAsync((uint)gasBlock, watched, tokens, CancellationToken.None)).Transfers);
    }

    [Fact]
    public async Task The_node_answers_for_the_decimals_the_built_in_tokens_are_defined_with()
    {
        await using var node = new FakeNeoNode();
        var client = new NeoChainClient(NeoChains.NeoN3(mainnet: false).ToChainProfile() with { RpcUrls = [node.Url] }, NullLogger<NeoChainClient>.Instance);

        Assert.Equal(("NEO", 0), await Info(TokenRegistry.NeoHash));
        Assert.Equal(("GAS", 8), await Info(TokenRegistry.GasHash));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetTokenInfoAsync("0x1111111111111111111111111111111111111111", CancellationToken.None));

        async Task<(string, int)> Info(string hash)
        {
            var info = await client.GetTokenInfoAsync(hash, CancellationToken.None);
            return (info.Symbol, info.Decimals);
        }
    }
}
