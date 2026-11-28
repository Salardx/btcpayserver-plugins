using System.Numerics;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.BNBChain;
using BTCPayServer.Plugins.Chains;
using BTCPayServer.Plugins.Chains.Payments;
using BTCPayServer.Plugins.Chains.Services;
using BTCPayServer.Plugins.Neo;
using BTCPayServer.Plugins.Tests.Host;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NBitcoin;
using NeoPaymentWatcher.Chains;
using NeoPaymentWatcher.Chains.Evm;
using NeoPaymentWatcher.Neo;

namespace BTCPayServer.Plugins.Tests;

/// <summary>
/// Tokens whose contract an operator names: with <c>{CHAIN}_TOKENS</c>, on Neo N3 (NEP-17) and on Neo X (ERC-20), or
/// with <c>{CHAIN}_{CURRENCY}_CONTRACT</c> behind a built-in token; and the check of their decimals against the chain.
/// </summary>
public class ConfiguredTokenTests
{
    const string Flm = "0xf0151f528127558851b39c2cd8aa47da7418ab28";
    const string Dollar = "0x1005d400bcc2a56b7352f09e273be3f9933a5fb1";
    const string NeoXToken = "0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAed";   // an EIP-55 test vector, as an explorer shows a contract
    const string Shop = "NWf1NLqnUEe55eq4TW3V1DwUhhhzJfrDTe";

    static readonly ChainDefinition N3 = NeoChains.NeoN3(mainnet: true);
    static readonly ChainDefinition NeoX = NeoChains.NeoX(mainnet: true);

    static IConfiguration Configuration(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    static PaymentMethodDefinition Method(ChainDefinition chain, string currency) => chain.PaymentMethods.Single(m => m.Currency == currency);

    [Fact]
    public void The_setting_is_read_only_on_a_chain_that_turns_it_on()
    {
        Assert.True(N3.TokensBySetting);
        Assert.True(NeoX.TokensBySetting);

        // Turned off, nothing is read: no token, and nothing to report either, not even for an entry that is no token.
        var off = ChainDefaults.ApplyConfiguration(N3 with { TokensBySetting = false }, Configuration(("NEO_TOKENS", $"FLM:{Flm}:8, not-a-token")));
        Assert.Equal(new[] { "GAS", "NEO", "BNEO" }, off.PaymentMethods.Select(m => m.Currency));
        Assert.Empty(off.ConfigurationProblems);

        // A chain of another plugin, which has no tests of such tokens, does not turn it on.
        var bsc = Assert.Single(BNBChains.Definition(ChainName.Mainnet, Configuration(("BSC_TOKENS", "TKN:0x1111111111111111111111111111111111111111:18:USD"))).Chains);
        Assert.False(bsc.TokensBySetting);
        Assert.DoesNotContain(bsc.PaymentMethods, m => m.Currency == "TKN");
        Assert.Empty(bsc.ConfigurationProblems);
    }

    [Fact]
    public void One_setting_adds_nep17_tokens_to_neo_n3()
    {
        var chain = ChainDefaults.ApplyConfiguration(N3, Configuration(
            ("NEO_TOKENS", $"FLM:{Flm}:8, fUSD : {Dollar[2..].ToUpperInvariant()} : 8 : usd")));

        Assert.Empty(chain.ConfigurationProblems);
        Assert.Equal(["GAS-NEO", "NEO-NEO", "BNEO-NEO", "FLM-NEO", "FUSD-NEO"], chain.PaymentMethods.Select(m => chain.PaymentMethodId(m).ToString()));

        var flm = Method(chain, "FLM");
        Assert.Equal((Flm, 8, 8, "NEO_TOKENS"), (flm.TokenHash, flm.Decimals, flm.Divisibility, flm.ConfiguredBy));
        Assert.True(flm.Configured);
        Assert.Equal("FLM on Neo N3", flm.DisplayName);
        Assert.Empty(flm.RateRules);          // no price of its own: the store's rate rules must price FLM

        // The code is upper case; names keep the spelling the operator chose. The hash is taken with or without "0x".
        var dollar = Method(chain, "FUSD");
        Assert.Equal((Dollar, "fUSD", "fUSD on Neo N3"), (dollar.TokenHash, dollar.CurrencyName, dollar.DisplayName));
        Assert.Equal(["FUSD_USD = 1", "FUSD_BTC = 1 / kraken(BTC_USD)", "FUSD_X = FUSD_BTC * BTC_X"], dollar.RateRules);

        Assert.Equal("FLM", chain.FindByToken(Flm)?.Currency);
        Assert.Contains(Flm, chain.TokenHashes());
        Assert.Equal($"neo:{Shop}?asset={Flm[2..]}&amount=12.5",
            ChainPaymentLinkExtension.Build(chain, flm, Shop, 12.5m, PaymentLinkFormat.Standard));
        // What is built in is not marked: only a contract a setting named is checked on chain.
        Assert.All(new[] { "GAS", "NEO", "BNEO" }, code => Assert.False(Method(chain, code).Configured));
    }

    [Fact]
    public void One_setting_adds_erc20_tokens_to_neo_x()
    {
        var definition = NeoChains.Definition(ChainName.Regtest, Configuration(("NEOX_TOKENS", $"USDT:{NeoXToken}:6:USD;WBTC:0x1111111111111111111111111111111111111111:8:BTC")));
        var neox = definition.Chains.Single(c => c.Id == "NEOX");

        Assert.Empty(neox.ConfigurationProblems);
        Assert.Equal(["GAS-NEOX", "USDT-NEOX", "WBTC-NEOX"], neox.PaymentMethods.Select(m => neox.PaymentMethodId(m).ToString()));
        var usdt = Method(neox, "USDT");
        Assert.Equal((NeoXToken.ToLowerInvariant(), 6, 6, "NEOX_TOKENS"), (usdt.TokenHash, usdt.Decimals, usdt.Divisibility, usdt.ConfiguredBy));
        Assert.Equal("USDT on Neo X (testnet)", usdt.DisplayName);
        Assert.Equal($"ethereum:{NeoXToken.ToLowerInvariant()}@12227332/transfer?address=0x2222222222222222222222222222222222222222&uint256=25000000",
            ChainPaymentLinkExtension.Build(neox, usdt, "0x2222222222222222222222222222222222222222", 25m, PaymentLinkFormat.Standard));
        Assert.Equal(["WBTC_BTC = 1", "WBTC_X = BTC_X"], Method(neox, "WBTC").RateRules);

        // The setting of one chain adds nothing to the other.
        Assert.Equal(["GAS-NEO", "NEO-NEO"], definition.Chains.Single(c => c.Id == "NEO").PaymentMethods.Select(m => $"{m.Currency}-NEO"));
    }

    [Fact]
    public void Decimals_set_how_far_a_token_divides()
    {
        var chain = ChainDefaults.ApplyConfiguration(N3, Configuration(
            ("NEO_TOKENS", $"WHOLE:{Flm}:0\nFINE:{Dollar}:18")));

        Assert.Equal((0, 0), (Method(chain, "WHOLE").Decimals, Method(chain, "WHOLE").Divisibility));
        // At most 8 decimals are shown, as for GAS on Neo X, which has 18 on chain.
        Assert.Equal((18, 8), (Method(chain, "FINE").Decimals, Method(chain, "FINE").Divisibility));
    }

    [Theory]
    [InlineData("FLM")]                                                              // no contract, no decimals
    [InlineData("FLM:0xf0151f528127558851b39c2cd8aa47da7418ab28")]                   // no decimals
    [InlineData("FLM:0xf0151f528127558851b39c2cd8aa47da7418ab28:8:USD:more")]        // too many parts
    [InlineData("FLM:0xf0151f:8")]                                                   // not a script hash
    [InlineData("FLM:NWf1NLqnUEe55eq4TW3V1DwUhhhzJfrDTe:8")]                         // an address is not a contract hash
    [InlineData("FLM:0xf0151f528127558851b39c2cd8aa47da7418ab28:eight")]
    [InlineData("FLM:0xf0151f528127558851b39c2cd8aa47da7418ab28:-1")]
    [InlineData("FLM:0xf0151f528127558851b39c2cd8aa47da7418ab28:25")]                // more decimals than amounts can carry
    [InlineData("F:0xf0151f528127558851b39c2cd8aa47da7418ab28:8")]                   // a code has at least two characters
    [InlineData("ELEVENCHARS:0xf0151f528127558851b39c2cd8aa47da7418ab28:8")]         // and at most ten
    [InlineData("1FLM:0xf0151f528127558851b39c2cd8aa47da7418ab28:8")]                // and starts with a letter
    [InlineData("FL-M:0xf0151f528127558851b39c2cd8aa47da7418ab28:8")]                // a dash would break the payment method id
    [InlineData("FLM:0xf0151f528127558851b39c2cd8aa47da7418ab28:8:FLM")]             // priced like itself
    [InlineData("FLM:0xf0151f528127558851b39c2cd8aa47da7418ab28:8:US$")]
    [InlineData("FLM:0xf0151f528127558851b39c2cd8aa47da7418ab28:8:SATS")]            // BTCPay Server reads SATS its own way
    [InlineData("GAS:0xf0151f528127558851b39c2cd8aa47da7418ab28:8")]                 // GAS is built in
    [InlineData("neo:0xf0151f528127558851b39c2cd8aa47da7418ab28:0")]                 // so is NEO, in any spelling
    [InlineData("WGAS:0xd2a4cff31913016155e38e474a2c06d08be276cf:8")]                // the GAS contract under another code
    [InlineData("USD:0xf0151f528127558851b39c2cd8aa47da7418ab28:6")]                 // a token is not the dollar: it would be priced as one
    [InlineData("try:0xf0151f528127558851b39c2cd8aa47da7418ab28:6")]                 // nor the lira
    [InlineData("BTC:0xf0151f528127558851b39c2cd8aa47da7418ab28:8:USD")]             // nor bitcoin, whose price a peg would rewrite for the whole server
    [InlineData("SATS:0xf0151f528127558851b39c2cd8aa47da7418ab28:0")]
    public void An_entry_that_cannot_be_used_is_left_out_and_reported_and_nothing_else_stops(string entry)
    {
        var chain = ChainDefaults.ApplyConfiguration(N3, Configuration(("NEO_TOKENS", $"{entry}, GOOD:{Dollar}:8")));

        var problem = Assert.Single(chain.ConfigurationProblems);
        Assert.StartsWith($"NEO_TOKENS has an entry that cannot be used, \"{entry}\": ", problem);
        Assert.EndsWith(" It was left out.", problem);
        // The built-in currencies and the entry next to it are untouched: a mistake never takes the plugin down.
        Assert.Equal(["GAS", "NEO", "BNEO", "GOOD"], chain.PaymentMethods.Select(m => m.Currency));
    }

    [Fact]
    public void A_code_or_a_contract_named_twice_keeps_the_first()
    {
        var chain = ChainDefaults.ApplyConfiguration(N3, Configuration(
            ("NEO_TOKENS", $"FLM:{Flm}:8,FLM:{Dollar}:8,FLM2:{Flm.ToUpperInvariant().Replace("0X", "0x")}:8")));

        Assert.Equal(["GAS", "NEO", "BNEO", "FLM"], chain.PaymentMethods.Select(m => m.Currency));
        Assert.Equal(Flm, Method(chain, "FLM").TokenHash);
        Assert.Equal(2, chain.ConfigurationProblems.Count);
        Assert.Contains("FLM is already a currency on Neo N3", chain.ConfigurationProblems[0]);
        Assert.Contains($"the contract {Flm} is already a payment method on Neo N3", chain.ConfigurationProblems[1]);
    }

    [Fact]
    public void An_empty_setting_adds_nothing()
    {
        foreach (var setting in new[] { "", " ", " , ;\n" })
        {
            var chain = ChainDefaults.ApplyConfiguration(N3, Configuration(("NEO_TOKENS", setting)));
            Assert.Equal(["GAS", "NEO", "BNEO"], chain.PaymentMethods.Select(m => m.Currency));
            Assert.Empty(chain.ConfigurationProblems);
        }
        Assert.Equal(["GAS"], ChainDefaults.ApplyConfiguration(NeoX, Configuration()).PaymentMethods.Select(m => m.Currency));
    }

    [Fact]
    public void A_token_is_priced_like_the_currency_the_setting_names()
    {
        (string Exchange, string Pair, decimal Rate)[] quoted =
        [
            ("binance", "NEO_USDT", 1.495m), ("kraken", "USDT_USD", 1m), ("kraken", "BTC_USD", 50_000m), ("kraken", "BTC_EUR", 45_000m),
            ("bitbank", "BTC_JPY", 7_500_000m), ("btcturk", "BTC_TRY", 2_000_000m),
        ];
        var chain = ChainDefaults.ApplyConfiguration(N3, Configuration(
            ("NEO_TOKENS", $"FUSD:{Dollar}:8:USD,WNEO:{Flm}:8:NEO,LIRA:0x1111111111111111111111111111111111111111:2:TRY,WBTC:0x2222222222222222222222222222222222222222:8:BTC")));
        Assert.Empty(chain.ConfigurationProblems);

        // A dollar token is one dollar with no market asked. Any other currency goes through bitcoin, at Kraken's
        // dollar rate, so it works whatever source the store prefers: no source quotes the dollar in euros or yen.
        var dollar = Method(chain, "FUSD").RateRules;
        Assert.Equal(1m, RateRuleCheck.Evaluate(dollar, "FUSD_USD"));
        Assert.Equal(0.9m, RateRuleCheck.Evaluate(dollar, "FUSD_EUR", quoted));
        Assert.Equal(0.9m, RateRuleCheck.EvaluateWith("kraken", dollar, "FUSD_EUR", quoted));
        Assert.Equal(150m, RateRuleCheck.EvaluateWith("bitbank", dollar, "FUSD_JPY", quoted));
        Assert.Equal(0.00002m, RateRuleCheck.Evaluate(dollar, "FUSD_BTC", quoted));

        // A wrapped NEO costs what NEO costs, by NEO's own rules, and exactly one NEO on an invoice in NEO.
        string[] wrapped = [.. NeoChains.NeoRateRules, .. Method(chain, "WNEO").RateRules];
        Assert.Equal(["WNEO_NEO = 1", "WNEO_X = NEO_X"], Method(chain, "WNEO").RateRules);
        Assert.Equal(1.495m, RateRuleCheck.Evaluate(wrapped, "WNEO_USD", quoted));
        Assert.Equal(1.3455m, RateRuleCheck.Evaluate(wrapped, "WNEO_EUR", quoted));
        Assert.Equal(1m, RateRuleCheck.Evaluate(wrapped, "WNEO_NEO"));

        // A peg to money Kraken does not quote bitcoin in goes through the store's own bitcoin price for it.
        var lira = Method(chain, "LIRA").RateRules;
        Assert.Equal(["LIRA_TRY = 1", "LIRA_BTC = 1 / BTC_TRY", "LIRA_X = LIRA_BTC * BTC_X"], lira);
        Assert.Equal(1m, RateRuleCheck.Evaluate(lira, "LIRA_TRY"));
        Assert.Equal(0.025m, RateRuleCheck.Evaluate(lira, "LIRA_USD", quoted));

        // A wrapped bitcoin is priced as bitcoin.
        var bitcoin = Method(chain, "WBTC").RateRules;
        Assert.Equal(1m, RateRuleCheck.Evaluate(bitcoin, "WBTC_BTC"));
        Assert.Equal(45_000m, RateRuleCheck.Evaluate(bitcoin, "WBTC_EUR", quoted));
    }

    [Fact]
    public void A_code_means_one_thing_across_the_chains_of_a_plugin()
    {
        // NEO has no decimals on Neo N3. A token on Neo X that took the code NEO with 18 would be shown wrong on one of the two.
        var clash = NeoChains.Definition(ChainName.Mainnet, Configuration(("NEOX_TOKENS", "NEO:0x1111111111111111111111111111111111111111:18")));
        var neox = clash.Chains.Single(c => c.Id == "NEOX");
        Assert.Equal(["GAS"], neox.PaymentMethods.Select(m => m.Currency));
        Assert.Contains("NEO is already a currency of this plugin, shown with 0 decimals where this token would be shown with 8", Assert.Single(neox.ConfigurationProblems));
        Assert.NotNull(new ChainPluginContext<ConfiguredTokenTests>(clash));

        // Under another code it is fine, and it can still be priced as NEO.
        var renamed = NeoChains.Definition(ChainName.Mainnet, Configuration(("NEOX_TOKENS", "XNEO:0x1111111111111111111111111111111111111111:18:NEO")));
        var context = new ChainPluginContext<ConfiguredTokenTests>(renamed);
        Assert.True(context.TryGetPaymentMethod(new PaymentMethodId("XNEO-NEOX"), out _, out var method));
        Assert.Equal(["XNEO_NEO = 1", "XNEO_X = NEO_X"], method.RateRules);

        // The same code on both chains is one currency, as GAS is: allowed when it is shown and priced alike...
        var same = NeoChains.Definition(ChainName.Mainnet, Configuration(
            ("NEO_TOKENS", $"FLM:{Flm}:8:USD"), ("NEOX_TOKENS", "FLM:0x1111111111111111111111111111111111111111:18:USD")));
        Assert.All(same.Chains, chain => Assert.Empty(chain.ConfigurationProblems));
        Assert.NotNull(new ChainPluginContext<ConfiguredTokenTests>(same));

        // ... and refused when the second chain would price it another way: only one price per code can stand.
        var priced = NeoChains.Definition(ChainName.Mainnet, Configuration(
            ("NEO_TOKENS", $"FLM:{Flm}:8:USD"), ("NEOX_TOKENS", "FLM:0x1111111111111111111111111111111111111111:18:NEO")));
        Assert.Contains("FLM is already a currency of this plugin and is priced differently there", Assert.Single(priced.Chains.Single(c => c.Id == "NEOX").ConfigurationProblems));
        Assert.Equal(["GAS"], priced.Chains.Single(c => c.Id == "NEOX").PaymentMethods.Select(m => m.Currency));

        // The built-in definitions are held to the same rule when a plugin is put together.
        var broken = new ChainPluginDefinition
        {
            Id = "Test",
            DisplayName = "Test",
            NavKey = "Test",
            ViewPrefix = "Test",
            Chains = [N3, NeoX with { PaymentMethods = [Method(NeoX, "GAS") with { Divisibility = 6 }] }],
        };
        Assert.Contains("GAS is shown with 8 decimals on one chain and 6 on another", Assert.Throws<ArgumentException>(() => new ChainPluginContext<ConfiguredTokenTests>(broken)).Message);
    }

    [Fact]
    public void Another_contract_behind_a_built_in_token_is_checked_like_a_configured_one()
    {
        var testnet = BNBChains.SmartChain(mainnet: false);

        // The BNB testnet has no canonical USDT: the operator names one, and its decimals are not known here.
        var named = ChainDefaults.ApplyConfiguration(testnet, Configuration(("BSC_USDT_CONTRACT", "0x337610d27c682E347C9cD60BD4b3b107C9d34dDd")));
        Assert.Equal("BSC_USDT_CONTRACT", Method(named, "USDT").ConfiguredBy);
        Assert.False(Method(named, "BNB").Configured);

        // Naming the contract the plugin was built with changes nothing.
        var mainnet = BNBChains.SmartChain(mainnet: true);
        var same = ChainDefaults.ApplyConfiguration(mainnet, Configuration(("BSC_USDT_CONTRACT", BNBChains.MainnetUsdt.ToUpperInvariant().Replace("0X", "0x"))));
        Assert.False(Method(same, "USDT").Configured);

        // A value that is no contract address leaves that token out and says so; the plugin and its other currencies go on.
        var invalid = ChainDefaults.ApplyConfiguration(mainnet, Configuration(("BSC_USDC_CONTRACT", "not-a-contract")));
        Assert.Equal(["BNB", "USDT"], invalid.PaymentMethods.Select(m => m.Currency));
        Assert.Equal("BSC_USDC_CONTRACT is not a BNB Smart Chain contract address: \"not-a-contract\". USDC on BNB Smart Chain was left out.", Assert.Single(invalid.ConfigurationProblems));

        // Two built-in tokens cannot be given the same contract: the setting that claims another currency's contract
        // is the one left out, whichever of the two currencies it belongs to, and the genuine one stays.
        var twice = ChainDefaults.ApplyConfiguration(mainnet, Configuration(("BSC_USDC_CONTRACT", BNBChains.MainnetUsdt)));
        Assert.Equal(["BNB", "USDT"], twice.PaymentMethods.Select(m => m.Currency));
        Assert.StartsWith("BSC_USDC_CONTRACT names the contract", Assert.Single(twice.ConfigurationProblems));
        var other = ChainDefaults.ApplyConfiguration(mainnet, Configuration(("BSC_USDT_CONTRACT", BNBChains.MainnetUsdc)));
        Assert.Equal(["BNB", "USDC"], other.PaymentMethods.Select(m => m.Currency));
        Assert.Equal(BNBChains.MainnetUsdc, Method(other, "USDC").TokenHash);
        Assert.False(Method(other, "USDC").Configured);
        Assert.Equal($"BSC_USDT_CONTRACT names the contract {BNBChains.MainnetUsdc}, which is already a payment method on BNB Smart Chain. USDT on BNB Smart Chain was left out.", Assert.Single(other.ConfigurationProblems));
    }

    [Fact]
    public async Task A_neo_n3_token_is_used_only_with_the_decimals_its_contract_reports()
    {
        await using var node = new FakeNeoNode();
        node.AddToken(Flm, "FLM", 8);
        var client = new NeoChainClient(NeoChains.NeoN3(mainnet: false).ToChainProfile() with { RpcUrls = [node.Url] }, NullLogger<NeoChainClient>.Instance);

        ChainDefinition With(params (string Key, string Value)[] settings) => ChainDefaults.ApplyConfiguration(NeoChains.NeoN3(mainnet: false), Configuration(settings));

        var right = With(("NEO_TOKENS", $"FLM:{Flm}:8"));
        var verified = await TokenChecks.CheckAsync(client, right, Method(right, "FLM"), CancellationToken.None);
        Assert.Equal(TokenCheckState.Verified, verified.State);
        Assert.True(verified.Verified);
        Assert.Null(verified.Problem);

        // With 6 where the contract has 8, a payment of 0.10 FLM would be read as 10 FLM.
        var wrong = With(("NEO_TOKENS", $"FLM:{Flm}:6"));
        var mismatch = await TokenChecks.CheckAsync(client, wrong, Method(wrong, "FLM"), CancellationToken.None);
        Assert.Equal(TokenCheckState.Mismatch, mismatch.State);
        Assert.False(mismatch.Verified);
        Assert.Equal($"FLM on Neo N3 (testnet) is off: it is counted with 6 decimals, but the contract {Flm} named in NEO_TOKENS has 8. Correct the setting and restart BTCPay Server.", mismatch.Problem);

        // The same goes for another contract behind bNEO: it is counted with 8 decimals, and this one has 8.
        var bneo = With(("NEO_BNEO_CONTRACT", Flm));
        Assert.Equal("NEO_BNEO_CONTRACT", Method(bneo, "BNEO").ConfiguredBy);
        Assert.True((await TokenChecks.CheckAsync(client, bneo, Method(bneo, "BNEO"), CancellationToken.None)).Verified);
        node.AddToken(Dollar, "ODD", 6);
        var odd = With(("NEO_BNEO_CONTRACT", Dollar));
        Assert.Equal($"bNEO on Neo N3 (testnet) is off: it is counted with 8 decimals, but the contract {Dollar} named in NEO_BNEO_CONTRACT has 6. Correct the setting and restart BTCPay Server.",
            (await TokenChecks.CheckAsync(client, odd, Method(odd, "BNEO"), CancellationToken.None)).Problem);

        // A contract that is not there cannot confirm anything: the token stays off, and the question is asked again.
        var missing = With(("NEO_TOKENS", "GHOST:0x1111111111111111111111111111111111111111:8"));
        var unknown = await TokenChecks.CheckAsync(client, missing, Method(missing, "GHOST"), CancellationToken.None);
        Assert.Equal(TokenCheckState.Unknown, unknown.State);
        Assert.StartsWith("GHOST on Neo N3 (testnet) is off until Neo N3 confirms the decimals of the contract 0x1111111111111111111111111111111111111111", unknown.Problem);

        // So does a node that does not answer, and a node of another network, which may know another contract by this hash.
        node.Throttle = true;
        Assert.Equal(TokenCheckState.Unknown, (await TokenChecks.CheckAsync(client, right, Method(right, "FLM"), CancellationToken.None)).State);
        node.Throttle = false;
        node.NetworkMagic = 860833102;
        var elsewhere = await TokenChecks.CheckAsync(client, right, Method(right, "FLM"), CancellationToken.None);
        Assert.Equal(TokenCheckState.Unknown, elsewhere.State);
        Assert.Contains("860833102", elsewhere.Problem);
        node.NetworkMagic = 894710606;

        // The built-in currencies are not asked about: nothing goes to the node.
        var before = node.Requests;
        Assert.True((await TokenChecks.CheckAsync(client, right, Method(right, "NEO"), CancellationToken.None)).Verified);
        Assert.Equal(before, node.Requests);
    }

    [Fact]
    public async Task A_neo_x_token_is_used_only_with_the_decimals_its_contract_reports()
    {
        const string Token = "0x1111111111111111111111111111111111111111";
        await using var node = new FakeEvmNode(chainId: 12227332);
        // symbol() answers "USDT" as an ABI string and decimals() answers 6; any other call reverts.
        node.Call = (to, data) => to != Token ? null : data switch
        {
            "0x95d89b41" => "0x" + 32.ToString("x64") + 4.ToString("x64") + Convert.ToHexStringLower("USDT"u8.ToArray()).PadRight(64, '0'),
            "0x313ce567" => "0x" + 6.ToString("x64"),
            _ => null,
        };
        var testnet = NeoChains.NeoX(mainnet: false);
        var client = new EvmChainClient(testnet.ToChainProfile() with { RpcUrls = [node.Url] }, NullLogger<EvmChainClient>.Instance);

        ChainDefinition With(string setting) => ChainDefaults.ApplyConfiguration(testnet, Configuration(("NEOX_TOKENS", setting)));

        var right = With($"USDT:{Token}:6:USD");
        Assert.True((await TokenChecks.CheckAsync(client, right, Method(right, "USDT"), CancellationToken.None)).Verified);

        var wrong = With($"USDT:{Token}:18:USD");
        var mismatch = await TokenChecks.CheckAsync(client, wrong, Method(wrong, "USDT"), CancellationToken.None);
        Assert.Equal(TokenCheckState.Mismatch, mismatch.State);
        Assert.Contains("it is counted with 18 decimals, but the contract 0x1111111111111111111111111111111111111111 named in NEOX_TOKENS has 6", mismatch.Problem);

        // An address without a token behind it answers nothing.
        var missing = With("GHOST:0x2222222222222222222222222222222222222222:6");
        Assert.Equal(TokenCheckState.Unknown, (await TokenChecks.CheckAsync(client, missing, Method(missing, "GHOST"), CancellationToken.None)).State);
    }

    [Fact]
    public async Task Payments_in_configured_tokens_are_read_from_the_chain_like_the_built_in_ones()
    {
        const string Customer = "NQGp42c1jC2Uom7bpLRsMseSSNk2A6vx2x";
        const string EvmShop = "0x2222222222222222222222222222222222222222";
        const string EvmCustomer = "0x62b6e27213824c6a2b983c018377d9bd0fdc5e17";
        const string Erc20 = "0xcccccccccccccccccccccccccccccccccccccccc";

        // Neo N3: a NEP-17 Transfer notification of the configured contract.
        await using var neo = new FakeNeoNode();
        var n3 = ChainDefaults.ApplyConfiguration(NeoChains.NeoN3(mainnet: false), Configuration(("NEO_TOKENS", $"FLM:{Flm}:8")));
        var neoClient = new NeoChainClient(n3.ToChainProfile() with { RpcUrls = [neo.Url] }, NullLogger<NeoChainClient>.Instance);
        Assert.True(neoClient.TryCanonicalizeAddress(Shop, out _, out var shopKey));
        var neoBlock = neo.AddBlock(out var neoTx, Customer, Shop, 1_250_000_000, contract: Flm);
        var nep17 = Assert.Single((await neoClient.ScanBlockAsync((uint)neoBlock, new HashSet<string> { shopKey }, n3.TokenHashes(), CancellationToken.None)).Transfers);
        var flm = n3.FindByToken(nep17.TokenHash);
        Assert.Equal(("FLM", neoTx, Shop), (flm?.Currency, nep17.TxId, nep17.To));
        Assert.Equal(12.5m, PaymentRecorder.ToDecimal(nep17.Amount, flm!.Decimals));

        // Neo X: a Transfer log of the configured ERC-20 contract, with 6 decimals where GAS has 18.
        await using var evm = new FakeEvmNode(chainId: 12227332);
        var neox = ChainDefaults.ApplyConfiguration(NeoChains.NeoX(mainnet: false), Configuration(("NEOX_TOKENS", $"XUSD:{Erc20}:6:USD")));
        var evmClient = new EvmChainClient(neox.ToChainProfile() with { RpcUrls = [evm.Url] }, NullLogger<EvmChainClient>.Instance);
        var evmBlock = evm.AddTokenTransfer(out var evmTx, Erc20, EvmCustomer, EvmShop, 25_000_000);
        var erc20 = Assert.Single((await evmClient.ScanBlockAsync((uint)evmBlock, new HashSet<string> { EvmShop }, neox.TokenHashes(), CancellationToken.None)).Transfers);
        var dollar = neox.FindByToken(erc20.TokenHash);
        Assert.Equal(("XUSD", evmTx, EvmShop), (dollar?.Currency, erc20.TxId, erc20.To));
        Assert.Equal(25m, PaymentRecorder.ToDecimal(erc20.Amount, dollar!.Decimals));
    }

    [Fact]
    public async Task The_chain_is_asked_once_about_a_token_and_again_after_a_question_that_failed()
    {
        await using var node = new FakeNeoNode();
        node.AddToken(Flm, "FLM", 8);
        var definition = NeoChains.Definition(ChainName.Regtest, Configuration(("NEO_JSONRPC_URI", node.Url), ("NEO_TOKENS", $"FLM:{Flm}:8,SHORT:{Dollar}:6")));
        var context = new ChainPluginContext<ConfiguredTokenTests>(definition);
        // The provider keeps the answers; its listener cursor store is not touched by this check.
        using var events = new EventAggregator(new Logs());
        var rpc = new ChainRpcProvider<ConfiguredTokenTests>(context, events, null!, NullLoggerFactory.Instance);
        var n3 = context.Chains.Single(c => c.Id == "NEO");

        // A question that failed stands for a while, so a token that cannot be read does not cost every invoice a round of calls ...
        node.Throttle = true;
        Assert.Equal(TokenCheckState.Unknown, (await rpc.CheckTokenAsync(n3, Method(n3, "FLM"), CancellationToken.None)).State);
        node.Throttle = false;
        var asked = node.Requests;
        Assert.Equal(TokenCheckState.Unknown, (await rpc.CheckTokenAsync(n3, Method(n3, "FLM"), CancellationToken.None)).State);
        Assert.Equal(asked, node.Requests);

        // ... and is then asked again. An answer is kept.
        rpc.RetryUnknownAfter = TimeSpan.Zero;
        Assert.True((await rpc.CheckTokenAsync(n3, Method(n3, "FLM"), CancellationToken.None)).Verified);
        asked = node.Requests;
        Assert.True((await rpc.CheckTokenAsync(n3, Method(n3, "FLM"), CancellationToken.None)).Verified);
        Assert.Equal(asked, node.Requests);

        // A difference is an answer too: SHORT is deployed with 8 decimals, the setting says 6, and that is kept.
        node.AddToken(Dollar, "SHORT", 8);
        Assert.Equal(TokenCheckState.Mismatch, (await rpc.CheckTokenAsync(n3, Method(n3, "SHORT"), CancellationToken.None)).State);
        asked = node.Requests;
        Assert.Equal(TokenCheckState.Mismatch, (await rpc.CheckTokenAsync(n3, Method(n3, "SHORT"), CancellationToken.None)).State);
        Assert.Equal(asked, node.Requests);

        // What the chain said stands when the store or node settings change: a contract keeps its decimals, and the
        // answer came from a node that proved to be on the right network.
        events.Publish(new ChainSettingsChanged { PluginId = context.PluginId });
        Assert.True((await rpc.CheckTokenAsync(n3, Method(n3, "FLM"), CancellationToken.None)).Verified);
        Assert.Equal(TokenCheckState.Mismatch, (await rpc.CheckTokenAsync(n3, Method(n3, "SHORT"), CancellationToken.None)).State);
        Assert.Equal(asked, node.Requests);
    }

    [Fact]
    public async Task A_payment_in_a_token_is_counted_with_the_decimals_the_chain_reports()
    {
        await using var node = new FakeNeoNode();
        node.AddToken(Flm, "FLM", 8);
        node.AddToken(Dollar, "SHORT", 8);
        var definition = NeoChains.Definition(ChainName.Regtest, Configuration(("NEO_JSONRPC_URI", node.Url), ("NEO_TOKENS", $"FLM:{Flm}:8,SHORT:{Dollar}:6,GHOST:0x1111111111111111111111111111111111111111:8")));
        var context = new ChainPluginContext<ConfiguredTokenTests>(definition);
        using var events = new EventAggregator(new Logs());
        var rpc = new ChainRpcProvider<ConfiguredTokenTests>(context, events, null!, NullLoggerFactory.Instance) { RetryUnknownAfter = TimeSpan.Zero };
        var n3 = context.Chains.Single(c => c.Id == "NEO");

        TokenTransfer Transfer(string token) => new("0xabc", 0, 120, 1_795_000_000_000, token, "NQGp42c1jC2Uom7bpLRsMseSSNk2A6vx2x", Shop, new BigInteger(1_250_000_000));
        Task<int?> Decimals(string currency) => rpc.DecimalsForRecordingAsync(n3, Method(n3, currency), Transfer(Method(n3, currency).TokenHash), CancellationToken.None);

        // A built-in token is counted with its own decimals, and the chain is not asked.
        var asked = node.Requests;
        Assert.Equal(8, await Decimals("GAS"));
        Assert.Equal(0, await Decimals("NEO"));
        Assert.Equal(asked, node.Requests);

        // A configured token is counted with what its contract reports.
        Assert.Equal(8, await Decimals("FLM"));

        // An invoice in SHORT may be open from before a restart that changed its decimals to 6. The contract says 8,
        // and the payment is counted with 8: the chain is right, the setting is not. New invoices stay refused.
        Assert.Equal(8, await Decimals("SHORT"));
        Assert.Equal(TokenCheckState.Mismatch, (await rpc.CheckTokenAsync(n3, Method(n3, "SHORT"), CancellationToken.None)).State);

        // A token the chain cannot answer for: the listener keeps its place and reads the block again ...
        var waiting = await Assert.ThrowsAsync<InvalidOperationException>(() => Decimals("GHOST"));
        Assert.EndsWith("A payment in it waits in block 120, transaction 0xabc; the block is read again.", waiting.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Decimals("GHOST"));
        // ... but not for long, because every other payment of the chain waits behind it: then this one payment is
        // left out, with a line in the log to settle it by hand.
        rpc.GiveUpAfter = TimeSpan.Zero;
        Assert.Null(await Decimals("GHOST"));

        // Had the contract answered in the meantime, the payment would have been counted.
        rpc.GiveUpAfter = TimeSpan.FromMinutes(3);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Decimals("GHOST"));
        node.AddToken("0x1111111111111111111111111111111111111111", "GHOST", 8);
        Assert.Equal(8, await Decimals("GHOST"));
    }

    [Fact]
    public async Task An_invoice_being_created_does_not_wait_long_for_a_node_that_hangs()
    {
        await using var node = new FakeNeoNode();
        node.AddToken(Flm, "FLM", 8);
        var definition = NeoChains.Definition(ChainName.Regtest, Configuration(("NEO_JSONRPC_URI", node.Url), ("NEO_TOKENS", $"FLM:{Flm}:8")));
        var context = new ChainPluginContext<ConfiguredTokenTests>(definition);
        using var events = new EventAggregator(new Logs());
        var rpc = new ChainRpcProvider<ConfiguredTokenTests>(context, events, null!, NullLoggerFactory.Instance);
        var n3 = context.Chains.Single(c => c.Id == "NEO");

        // With a deadline that has already passed, the check comes back as "could not be asked" and keeps nothing ...
        var late = await rpc.CheckTokenAsync(n3, Method(n3, "FLM"), TimeSpan.Zero);
        Assert.Equal(TokenCheckState.Unknown, late.State);
        Assert.Contains("the node did not answer within", late.Problem);
        // ... so the next caller asks the chain and gets its answer.
        Assert.True((await rpc.CheckTokenAsync(n3, Method(n3, "FLM"), TimeSpan.FromSeconds(30))).Verified);
    }
}
