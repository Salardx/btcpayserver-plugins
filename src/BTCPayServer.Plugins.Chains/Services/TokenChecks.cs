using System.Diagnostics.CodeAnalysis;
using NeoPaymentWatcher.Chains;

namespace BTCPayServer.Plugins.Chains.Services;

public enum TokenCheckState
{
    /// <summary>The chain reports the decimals the payment method works with: payments are read right.</summary>
    Verified,
    /// <summary>The chain reports other decimals: every payment would be misread, so the method stays off until the setting is corrected.</summary>
    Mismatch,
    /// <summary>The chain could not be asked, or the contract did not answer as a token: asked again later.</summary>
    Unknown,
}

/// <summary>What the chain says about the decimals of a token whose contract an operator named, with the reason when the method cannot be used.</summary>
public sealed class TokenCheck
{
    TokenCheck(TokenCheckState state, string? problem, int? chainDecimals)
    {
        State = state;
        Problem = problem;
        ChainDecimals = chainDecimals;
    }

    /// <summary>A built-in token: nothing was asked.</summary>
    public static readonly TokenCheck Fine = new(TokenCheckState.Verified, null, null);

    public static TokenCheck Confirmed(int chainDecimals) => new(TokenCheckState.Verified, null, chainDecimals);

    public static TokenCheck Mismatch(string problem, int chainDecimals) => new(TokenCheckState.Mismatch, problem, chainDecimals);

    public static TokenCheck Unknown(string problem) => new(TokenCheckState.Unknown, problem, null);

    public TokenCheckState State { get; }

    public string? Problem { get; }

    /// <summary>The decimals the contract itself reports, when the chain answered: the same as the setting's, or the truth where the setting is wrong.</summary>
    public int? ChainDecimals { get; }

    [MemberNotNullWhen(false, nameof(Problem))]
    public bool Verified => State == TokenCheckState.Verified;
}

public static class TokenChecks
{
    /// <summary>
    /// Asks the chain for the decimals of a token whose contract a setting named (<c>{CHAIN}_TOKENS</c> or
    /// <c>{CHAIN}_{CURRENCY}_CONTRACT</c>) and compares them with the decimals the payment method counts with. With
    /// two decimals too few on our side, a hundredth of the amount would settle an invoice, so a difference switches
    /// the method off, and so does a contract that cannot be read. The node is first asked which network it is on:
    /// another network may have another contract at the same address. Built-in tokens are not asked.
    /// </summary>
    public static async Task<TokenCheck> CheckAsync(IChainClient client, ChainDefinition chain, PaymentMethodDefinition method, CancellationToken ct)
    {
        if (!method.Configured)
            return TokenCheck.Fine;
        int decimals;
        try
        {
            await client.VerifyNetworkAsync(ct);
            decimals = (await client.GetTokenInfoAsync(method.TokenHash, ct)).Decimals;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return TokenCheck.Unknown(
                $"{method.DisplayName} is off until {chain.DisplayName} confirms the decimals of the contract {method.TokenHash}: {ex.GetBaseException().Message}");
        }
        return decimals == method.Decimals
            ? TokenCheck.Confirmed(decimals)
            : TokenCheck.Mismatch(
                $"{method.DisplayName} is off: it is counted with {method.Decimals} decimals, but the contract {method.TokenHash} named in {method.ConfiguredBy} has {decimals}. Correct the setting and restart BTCPay Server.",
                decimals);
    }
}
