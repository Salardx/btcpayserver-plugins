namespace BTCPayServer.Plugins.Chains;

/// <summary>
/// Default rate rules for a currency that a source quotes in dollars. A dollar invoice takes that price as it is.
/// Every other currency goes through bitcoin: the currency in bitcoin at a named BTC/USD rate, then bitcoin in the
/// store's currency at the store's own source. Bitcoin is the one thing every BTCPay Server store can price in its
/// own money; no rate source quotes one fiat currency in another, so a rule that went through the dollar
/// (<c>X = USD price * USD_X</c>) priced dollar invoices and nothing else.
/// </summary>
public static class DefaultRateRules
{
    /// <summary>The three rules for <paramref name="currency"/>.</summary>
    /// <param name="currency">The currency code: "GAS".</param>
    /// <param name="inDollars">Its dollar price in rule syntax: "coinbasepro(NEAR_USD)", "binance(GAS_USDT) * kraken(USDT_USD)".</param>
    /// <param name="bitcoinInDollars">
    /// Where the bitcoin leg takes BTC/USD from. Kraken by default, which BTCPay Server's reader always asks for that
    /// pair, so the rule holds in a store whose preferred source quotes bitcoin in yen or lira only.
    /// </param>
    public static string[] ThroughBitcoin(string currency, string inDollars, string bitcoinInDollars = "kraken(BTC_USD)") =>
    [
        $"{currency}_USD = {inDollars}",
        $"{currency}_BTC = {currency}_USD / {bitcoinInDollars}",
        $"{currency}_X = {currency}_BTC * BTC_X",
    ];
}
