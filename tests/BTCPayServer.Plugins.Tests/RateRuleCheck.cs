using BTCPayServer.Hosting;
using BTCPayServer.Rating;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.Tests;

/// <summary>
/// Runs a plugin's default rate rules through BTCPay Server's own rule engine, inside the rules a real store has:
/// BTCPay Server's recommended source for each currency (a store that kept "recommended"), or one preferred source
/// for every pair (a store that chose one). Only the rates a test supplies exist, so a test names the pairs the real
/// sources quote: Kraken quotes bitcoin in dollars, euros and five more currencies, USDT and USDC in dollars, and no
/// fiat currency in another.
/// </summary>
internal static class RateRuleCheck
{
    /// <summary>The rate of <paramref name="pair"/> in a store that kept BTCPay Server's recommended sources. Fails when the rules do not parse or need a rate the test did not supply.</summary>
    public static decimal Evaluate(IEnumerable<string> rules, string pair, params (string Exchange, string Pair, decimal Rate)[] rates) =>
        EvaluateWith(null, rules, pair, rates);

    /// <summary>The same in a store that chose one source for every pair ("kraken", "bitbank", "btcturk").</summary>
    public static decimal EvaluateWith(string? preferredExchange, IEnumerable<string> rules, string pair, params (string Exchange, string Pair, decimal Rate)[] rates)
    {
        var rule = Rule(preferredExchange, rules, pair, rates);
        Assert.True(rule.Reevaluate(), $"{pair}: {string.Join(", ", rule.Errors)} in {rule}");
        return rule.BidAsk!.Bid;
    }

    /// <summary>Whether the rules find a rate for <paramref name="pair"/> at all with the rates given.</summary>
    public static bool Finds(string? preferredExchange, IEnumerable<string> rules, string pair, params (string Exchange, string Pair, decimal Rate)[] rates) =>
        Rule(preferredExchange, rules, pair, rates).Reevaluate();

    static RateRule Rule(string? preferredExchange, IEnumerable<string> rules, string pair, (string Exchange, string Pair, decimal Rate)[] rates)
    {
        // The store's rules as BTCPay Server composes them: the plugin's rules, then its recommendation per currency,
        // or the store's one preferred source in their place.
        var services = new ServiceCollection();
        BTCPayServerServices.RegisterExchangeRecommendations(services);
        services.AddSingleton(new DefaultRules(rules.ToArray()));
        using var provider = services.BuildServiceProvider();
        var script = new DefaultRulesCollection(provider.GetServices<DefaultRules>()).WithPreferredExchange(preferredExchange);
        var rule = script.GetRuleFor(CurrencyPair.Parse(pair));
        foreach (var (exchange, quoted, rate) in rates)
            rule.ExchangeRates.SetRate(exchange, CurrencyPair.Parse(quoted), new BidAsk(rate));
        return rule;
    }
}
