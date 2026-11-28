using System.Globalization;
using BTCPayServer.Rating;
using BTCPayServer.Services.Rates;

namespace BTCPayServer.Plugins.Chains;

/// <summary>
/// Tokens an operator adds to a chain with one setting, <c>{CHAIN}_TOKENS</c>: entries separated by commas,
/// semicolons or line breaks, each <c>CODE:contract:decimals</c> or <c>CODE:contract:decimals:PEG</c>.
/// CODE becomes the currency code in BTCPay Server (2 to 10 letters and digits, starting with a letter; names keep
/// it as typed, the code is its upper case). PEG prices the token one for one with a currency BTCPay Server can
/// already price: USD for a dollar token, NEO for a wrapped NEO. Without it the store's own rate rules price the code.
/// An entry that cannot be used is left out and reported; the other entries and the plugin go on.
/// The setting is read only on a chain that turns it on (<see cref="ChainDefinition.TokensBySetting"/>).
/// </summary>
public static class ConfiguredTokens
{
    /// <summary>The most decimals a token may have: NEAR's own coin has 24, and amounts are kept as decimals of 28 digits.</summary>
    internal const int MaxDecimals = 24;

    /// <summary>At most this many decimals are shown, as for the built-in currencies, so amounts stay readable.</summary>
    const int MaxDivisibility = 8;

    static readonly char[] EntrySeparators = [',', ';', '\r', '\n'];

    /// <summary>The currencies BTCPay Server's Kraken source quotes bitcoin in. A peg to one of them is read from Kraken whatever source the store prefers.</summary>
    static readonly HashSet<string> KrakenQuotesBitcoinIn = new(StringComparer.Ordinal) { "USD", "EUR", "GBP", "CAD", "CHF", "JPY", "AUD" };

    /// <summary>
    /// The currencies BTCPay Server itself knows, from its own currency table: all of them, and the fiat ones. A token
    /// cannot take the code of any of them: it would be priced as that currency, and a peg would rewrite that
    /// currency's price for the whole server. A peg to a fiat one is priced through bitcoin, because no rate source
    /// quotes one fiat currency in another.
    /// </summary>
    static readonly Lazy<(HashSet<string> All, HashSet<string> Fiat)> ServerCurrencies = new(() =>
    {
        var fiat = new HashSet<string>(KrakenQuotesBitcoinIn, StringComparer.Ordinal);
        // SATS is always read as a hundred-millionth of a bitcoin by BTCPay Server's rate rules, whatever a plugin adds.
        var all = new HashSet<string>(KrakenQuotesBitcoinIn, StringComparer.Ordinal) { "BTC", "SATS" };
        try
        {
            var table = new AssemblyCurrencyDataProvider(typeof(BidAsk).Assembly, "BTCPayServer.Rating.Currencies.json");
            foreach (var currency in table.LoadCurrencyData(CancellationToken.None).GetAwaiter().GetResult())
            {
                if (currency.Code is not { Length: > 0 })
                    continue;
                var code = currency.Code.ToUpperInvariant();
                all.Add(code);
                if (!currency.Crypto)
                    fiat.Add(code);
            }
        }
        catch (InvalidOperationException)
        {
            // A BTCPay Server that ships its table under another name: the currencies named above still count.
        }
        return (all, fiat);
    });

    /// <summary>The name of the setting for a chain: "NEO_TOKENS", "NEOX_TOKENS".</summary>
    public static string SettingKey(ChainDefinition chain) => $"{chain.Id}_TOKENS";

    /// <summary>
    /// Reads the setting into payment methods. An entry that is malformed, repeats a code or a contract, or collides
    /// with one of the chain's <paramref name="existing"/> methods or with a currency on one of the plugin's
    /// <paramref name="earlier"/> chains is left out, and what is wrong with it is added to <paramref name="problems"/>.
    /// </summary>
    public static IReadOnlyList<PaymentMethodDefinition> Parse(ChainDefinition chain, string? setting,
        IReadOnlyCollection<PaymentMethodDefinition> existing, IReadOnlyCollection<PaymentMethodDefinition> earlier, ICollection<string> problems)
    {
        var key = SettingKey(chain);
        var tokens = new List<PaymentMethodDefinition>();
        foreach (var entry in (setting ?? "").Split(EntrySeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Read(chain, key, entry, [.. existing, .. tokens], earlier, out var token) is { } problem)
                problems.Add($"{key} has an entry that cannot be used, \"{entry}\": {problem}. It was left out.");
            else
                tokens.Add(token!);
        }
        return tokens;
    }

    /// <summary>One entry as a payment method, or the reason it cannot be one.</summary>
    static string? Read(ChainDefinition chain, string key, string entry, PaymentMethodDefinition[] onChain, IReadOnlyCollection<PaymentMethodDefinition> earlier, out PaymentMethodDefinition? token)
    {
        token = null;
        var parts = entry.Split(':', StringSplitOptions.TrimEntries);
        if (parts.Length is not (3 or 4))
            return "write a token as CODE:contract:decimals, or CODE:contract:decimals:PEG to price it like another currency";

        var name = parts[0];
        var code = name.ToUpperInvariant();
        if (!IsCurrencyCode(code))
            return $"the code must be 2 to {CurrencyNameTable.MaxCurrencyCodeLength} letters and digits and start with a letter";
        if (ServerCurrencies.Value.All.Contains(code))
            return $"{code} is a currency BTCPay Server already has, and the token would be priced as that currency; give the token another code";
        if (!ChainDefaults.TryNormalizeContract(chain, parts[1], out var hash))
            return $"{parts[1]} is not a {chain.DisplayName} contract address";
        if (!int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var decimals) || decimals > MaxDecimals)
            return $"the decimals must be a number from 0 to {MaxDecimals}";

        string? peg = null;
        if (parts.Length == 4)
        {
            peg = parts[3].ToUpperInvariant();
            if (!IsCurrencyCode(peg) || peg == code || peg == "SATS")
                return "the currency to price it like must be another currency code, such as USD";
        }

        if (onChain.Any(m => m.Currency == code))
            return $"{code} is already a currency on {chain.DisplayName}; give the token another code";
        if (onChain.Any(m => string.Equals(m.TokenHash, hash, StringComparison.OrdinalIgnoreCase)))
            return $"the contract {hash} is already a payment method on {chain.DisplayName}";

        var divisibility = Math.Min(decimals, MaxDivisibility);
        var rules = peg is null ? [] : PegRules(code, peg);
        // BTCPay Server keeps one precision and one price per currency code, so a code used on two chains of a plugin
        // must mean the same there: GAS does on both Neo chains.
        if (earlier.FirstOrDefault(m => m.Currency == code) is { } elsewhere)
        {
            if (elsewhere.Divisibility != divisibility)
                return $"{code} is already a currency of this plugin, shown with {elsewhere.Divisibility} decimals where this token would be shown with {divisibility}; give the token another code";
            if (!elsewhere.RateRules.SequenceEqual(rules, StringComparer.Ordinal))
                return $"{code} is already a currency of this plugin and is priced differently there; give the token another code";
        }

        token = new PaymentMethodDefinition
        {
            Currency = code,
            CurrencyName = name,
            DisplayName = chain.NetworkLabel == "mainnet" ? $"{name} on {chain.DisplayName}" : $"{name} on {chain.DisplayName} ({chain.NetworkLabel})",
            TokenHash = hash,
            Decimals = decimals,
            Divisibility = divisibility,
            RateRules = rules,
            ConfiguredBy = key,
        };
        return null;
    }

    /// <summary>
    /// The rules that price a token one for one with another currency. One token is one unit of the peg. For any
    /// other currency: a peg to bitcoin is priced as bitcoin; a peg to money goes through bitcoin, the one pair every
    /// store can price in its own currency (at Kraken's rate where Kraken quotes bitcoin in that money, so the store's
    /// preferred source does not matter); a peg to a coin is priced by that coin's own rules, as bNEO is by NEO's.
    /// </summary>
    internal static string[] PegRules(string code, string peg)
    {
        if (peg == "BTC")
            return [$"{code}_BTC = 1", $"{code}_X = BTC_X"];
        if (ServerCurrencies.Value.Fiat.Contains(peg))
        {
            var bitcoinInPeg = KrakenQuotesBitcoinIn.Contains(peg) ? $"kraken(BTC_{peg})" : $"BTC_{peg}";
            return [$"{code}_{peg} = 1", $"{code}_BTC = 1 / {bitcoinInPeg}", $"{code}_X = {code}_BTC * BTC_X"];
        }
        return [$"{code}_{peg} = 1", $"{code}_X = {peg}_X"];
    }

    static bool IsCurrencyCode(string value) =>
        value.Length is >= 2 and <= CurrencyNameTable.MaxCurrencyCodeLength
        && char.IsAsciiLetterUpper(value[0])
        && value.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c));
}
