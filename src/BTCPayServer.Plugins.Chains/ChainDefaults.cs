using System.Reflection;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Configuration;
using BTCPayServer.Plugins.Chains.Near;
using BTCPayServer.Plugins.Chains.Solana;
using Microsoft.Extensions.Configuration;
using NeoPaymentWatcher.Chains.Evm;
using NeoPaymentWatcher.Neo;

namespace BTCPayServer.Plugins.Chains;

/// <summary>Configuration and server-side overrides applied on top of a plugin's built-in chain definitions.</summary>
public static class ChainDefaults
{
    /// <summary>
    /// <c>{CHAIN}_JSONRPC_URI</c> replaces the default nodes, <c>{CHAIN}_{CURRENCY}_CONTRACT</c> sets or replaces the
    /// contract of a built-in token, and on a chain that takes them (<see cref="ChainDefinition.TokensBySetting"/>)
    /// <c>{CHAIN}_TOKENS</c> adds tokens of the operator's own choice (<see cref="ConfiguredTokens"/>).
    /// A built-in token without a contract on this network is dropped, so a plugin
    /// can offer a token on mainnet only and still let a testnet operator supply one. A setting that cannot be used
    /// leaves its token out and is reported in <see cref="ChainDefinition.ConfigurationProblems"/>; it never throws,
    /// because BTCPay Server disables a plugin that throws while it starts, and every other payment with it.
    /// </summary>
    public static ChainDefinition ApplyConfiguration(ChainDefinition chain, IConfiguration configuration) =>
        ApplyConfiguration([chain], configuration)[0];

    /// <summary>
    /// The same for a plugin with several chains, read in order. A currency code means one thing across them (GAS on
    /// both Neo chains), so a token may not take a code that another chain of the plugin shows or prices differently.
    /// </summary>
    public static ChainDefinition[] ApplyConfiguration(IReadOnlyList<ChainDefinition> chains, IConfiguration configuration)
    {
        var applied = new List<ChainDefinition>();
        for (var i = 0; i < chains.Count; i++)
        {
            PaymentMethodDefinition[] elsewhere = [.. applied.SelectMany(c => c.PaymentMethods), .. chains.Skip(i + 1).SelectMany(c => c.PaymentMethods)];
            applied.Add(Apply(chains[i], configuration, elsewhere));
        }
        return [.. applied];
    }

    static ChainDefinition Apply(ChainDefinition chain, IConfiguration configuration, PaymentMethodDefinition[] elsewhere)
    {
        var problems = new List<string>();
        var methods = new List<PaymentMethodDefinition>();
        foreach (var method in chain.PaymentMethods)
        {
            var resolved = method;
            var key = $"{chain.Id}_{method.Currency}_CONTRACT";
            if (!method.IsNative && configuration.GetOrDefault<string?>(key, null) is { } contract && !string.IsNullOrWhiteSpace(contract))
            {
                if (!TryNormalizeContract(chain, contract, out var hash))
                {
                    problems.Add($"{key} is not a {chain.DisplayName} contract address: \"{contract.Trim()}\". {method.DisplayName} was left out.");
                    continue;
                }
                // Another contract than the one the plugin was built with: its decimals are confirmed on chain before use.
                if (hash != method.TokenHash)
                {
                    // The contract of another currency of the chain, built in or named by an earlier setting, stays that
                    // currency's: the setting that claims it a second time is the one left out.
                    if (chain.PaymentMethods.Any(other => other != method && string.Equals(other.TokenHash, hash, StringComparison.OrdinalIgnoreCase))
                        || methods.Any(m => string.Equals(m.TokenHash, hash, StringComparison.OrdinalIgnoreCase)))
                    {
                        problems.Add($"{key} names the contract {hash}, which is already a payment method on {chain.DisplayName}. {method.DisplayName} was left out.");
                        continue;
                    }
                    resolved = method with { TokenHash = hash, ConfiguredBy = key };
                }
            }
            if (resolved.TokenHash.Length == 0)
                continue;
            methods.Add(resolved);
        }
        if (chain.TokensBySetting)
            methods.AddRange(ConfiguredTokens.Parse(chain, configuration.GetOrDefault<string?>(ConfiguredTokens.SettingKey(chain), null), methods, elsewhere, problems));
        return chain with
        {
            JsonRpcUris = Override(configuration.GetOrDefault<string?>($"{chain.Id}_JSONRPC_URI", null), chain.JsonRpcUris),
            PaymentMethods = methods,
            ConfigurationProblems = problems,
        };
    }

    /// <summary>A token contract as the chain spells it: lowercase hex on Neo N3 and EVM chains, an account id on NEAR, the mint address on Solana.</summary>
    internal static bool TryNormalizeContract(ChainDefinition chain, string contract, out string hash) =>
        chain.IsEvm
            ? EvmHex.TryNormalizeAddress(contract, out hash)
            : chain.IsNear
                ? NearAccountId.TryNormalize(contract, out hash)
                : chain.IsSolana
                    ? SolanaAddress.TryNormalize(contract, out hash)
                    : NeoAddress.TryNormalizeContractHash(contract, out hash);

    public static string[] Override(string? uri, string[] defaults) => string.IsNullOrWhiteSpace(uri) ? defaults : [uri.Trim()];

    public static string ServerSettingsKey(ChainDefinition chain) => $"Chains.{chain.Id}.Server";

    public static async Task<ChainDefinition> OverrideWithServerSettingsAsync(ChainDefinition chain, ISettingsRepository settings)
    {
        var saved = await settings.GetSettingAsync<ChainServerSettings>(ServerSettingsKey(chain));
        return chain with { JsonRpcUris = Override(saved?.JsonRpcUri, chain.JsonRpcUris) };
    }

    /// <summary>An embedded SVG as a data URI, for the checkout's payment method icon.</summary>
    public static string EmbeddedImage(Assembly assembly, string resourceName)
    {
        using var icon = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"The embedded resource {resourceName} is missing.");
        using var buffer = new MemoryStream();
        icon.CopyTo(buffer);
        return "data:image/svg+xml;base64," + Convert.ToBase64String(buffer.ToArray());
    }
}
