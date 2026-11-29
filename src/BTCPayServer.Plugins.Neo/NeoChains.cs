using BTCPayServer.Plugins.Chains;
using Microsoft.Extensions.Configuration;
using NBitcoin;
using NeoPaymentWatcher.Chains;
using NeoPaymentWatcher.Services;

namespace BTCPayServer.Plugins.Neo;

/// <summary>
/// GAS, NEO and bNEO on Neo N3 and GAS on Neo X, plus any NEP-17 or ERC-20 token an operator names in
/// <c>NEO_TOKENS</c> or <c>NEOX_TOKENS</c>. BTCPay's own network type picks mainnet or testnet for both chains;
/// regtest counts as testnet.
/// </summary>
public static class NeoChains
{
    /// <summary>
    /// GAS is priced from Binance's GAS/USDT pair and Kraken's dollar rate for USDT. Every currency but the dollar
    /// goes through bitcoin: GAS in bitcoin at Kraken's BTC/USD, then bitcoin in the store's currency at the store's
    /// own source, which every store has (no rate source quotes one fiat currency in another, so a rule that went
    /// through the dollar would find no euro price). The rules used Binance's GAS/BTC pair before, which Binance
    /// stopped trading on 19 November 2026, and NEO/BTC with it: from then on an invoice in dollars or euros found no GAS rate.
    /// </summary>
    internal static readonly string[] GasRateRules = ["GAS_USDT = binance(GAS_USDT)", .. DefaultRateRules.ThroughBitcoin("GAS", "binance(GAS_USDT) * kraken(USDT_USD)")];

    /// <summary>NEO, priced the same way from Binance's NEO/USDT pair.</summary>
    internal static readonly string[] NeoRateRules = ["NEO_USDT = binance(NEO_USDT)", .. DefaultRateRules.ThroughBitcoin("NEO", "binance(NEO_USDT) * kraken(USDT_USD)")];

    /// <summary>
    /// bNEO is priced as NEO, by NEO's rules. Its contract mints one bNEO for each NEO sent to it and returns the
    /// NEO for a fee of 0.001 GAS per NEO, so the two stay at par; an invoice in NEO is one bNEO per NEO.
    /// </summary>
    internal static readonly string[] BneoRateRules =
    [
        "BNEO_NEO = 1",
        "BNEO_X = NEO_X",
    ];

    /// <summary>BurgerNEO, the bNEO contract of NeoBurger on Neo N3 mainnet (8 decimals). NeoBurger's registry names no testnet contract.</summary>
    internal const string MainnetBneo = "0x48c40d4666f93408be1bef038b6722404d9a4c2a";

    static readonly string Image = ChainDefaults.EmbeddedImage(typeof(NeoChains).Assembly, "BTCPayServer.Plugins.Neo.neo.svg");

    public static ChainPluginDefinition Definition(ChainName network, IConfiguration configuration)
    {
        var mainnet = network == ChainName.Mainnet;
        return new ChainPluginDefinition
        {
            Id = "Neo",
            DisplayName = "Neo",
            NavKey = NeoPlugin.PluginNavKey,
            ViewPrefix = "Neo",
            Chains = ChainDefaults.ApplyConfiguration([NeoN3(mainnet), NeoX(mainnet)], configuration),
        };
    }

    /// <summary>
    /// Neo N3, final at one block (dBFT). GAS and NEO are native contracts with the same hash on every N3 network.
    /// NEO has no decimals: BTCPay Server rounds the amount due up to whole NEO, and paying exactly that amount
    /// settles the invoice without counting as an overpayment. bNEO is NEO in a NEP-17 token with 8 decimals, for
    /// exact amounts; on the testnet it appears when <c>NEO_BNEO_CONTRACT</c> names a contract.
    /// </summary>
    internal static ChainDefinition NeoN3(bool mainnet) => new()
    {
        Id = "NEO",
        Kind = ChainProfile.NeoN3,
        DisplayName = "Neo N3",
        NetworkLabel = mainnet ? "mainnet" : "testnet",
        NativeSymbol = "GAS",
        NativeDecimals = 8,
        NetworkMagic = mainnet ? 860833102u : 894710606u,
        // Two nodes of two operators and two implementations, both over TLS: COZ runs NeoGo, NGD the C# node. What a
        // node reports is taken as the truth about payments, so none is reached over plain HTTP, where anybody on the
        // way could answer in its place.
        JsonRpcUris = mainnet
            ? ["https://mainnet1.neo.coz.io:443", "https://n3seed1.ngd.network:10332"]
            : ["https://testnet1.neo.coz.io:443", "https://n3seed1.ngd.network:20332"],
        BlockExplorerLink = mainnet ? "https://dora.coz.io/transaction/neo3/mainnet/{0}" : "https://dora.coz.io/transaction/neo3/testnet/{0}",
        CryptoImagePath = Image,
        // A block every three seconds, on mainnet and on the testnet (3.15 s over 400 blocks, measured 29 November 2026).
        BlockTimeSeconds = 3,
        FinalityBlocks = 0,
        TokensBySetting = true,
        PaymentMethods =
        [
            new PaymentMethodDefinition
            {
                Currency = "GAS",
                CurrencyName = "Neo GAS",
                DisplayName = Name("GAS", "Neo N3", mainnet),
                TokenHash = TokenRegistry.GasHash,
                Decimals = 8,
                Divisibility = 8,
                RateRules = GasRateRules,
            },
            new PaymentMethodDefinition
            {
                Currency = "NEO",
                CurrencyName = "Neo",
                DisplayName = Name("NEO", "Neo N3", mainnet),
                TokenHash = TokenRegistry.NeoHash,
                Decimals = 0,
                Divisibility = 0,
                RateRules = NeoRateRules,
            },
            new PaymentMethodDefinition
            {
                Currency = "BNEO",
                CurrencyName = "BurgerNEO",
                DisplayName = Name("bNEO", "Neo N3", mainnet),
                TokenHash = mainnet ? MainnetBneo : "",
                Decimals = 8,
                Divisibility = 8,
                RateRules = BneoRateRules,
            },
        ],
    };

    /// <summary>GAS is the native coin of Neo X: 18 decimals on chain, shown with 8 so amounts stay readable. Also dBFT.</summary>
    internal static ChainDefinition NeoX(bool mainnet) => new()
    {
        Id = "NEOX",
        Kind = ChainProfile.Evm,
        DisplayName = "Neo X",
        NetworkLabel = mainnet ? "mainnet" : "testnet",
        NativeSymbol = "GAS",
        NativeDecimals = 18,
        ChainId = mainnet ? 47763 : 12227332,
        JsonRpcUris = mainnet
            ? ["https://mainnet-1.rpc.banelabs.org", "https://mainnet-2.rpc.banelabs.org"]
            : ["https://neoxt4seed1.ngd.network", "https://neoxt4seed2.ngd.network"],
        BlockExplorerLink = mainnet ? "https://xexplorer.neo.org/tx/{0}" : "https://xt4scan.ngd.network/tx/{0}",
        CryptoImagePath = Image,
        // Mainnet makes a block every 8.8 seconds and the testnet every 5.1 (over 400 blocks, measured 29 November 2026).
        BlockTimeSeconds = mainnet ? 9 : 5,
        FinalityBlocks = 0,
        TokensBySetting = true,
        PaymentMethods =
        [
            new PaymentMethodDefinition
            {
                Currency = "GAS",
                CurrencyName = "Neo GAS",
                DisplayName = Name("GAS", "Neo X", mainnet),
                TokenHash = TokenRegistry.Native,
                Decimals = 18,
                Divisibility = 8,
                RateRules = GasRateRules,
            },
        ],
    };

    static string Name(string currency, string chain, bool mainnet) => mainnet ? $"{currency} on {chain}" : $"{currency} on {chain} (testnet)";
}
