using System.Numerics;

namespace NeoPaymentWatcher.Chains;

public sealed record TokenInfo(string Hash, string Symbol, int Decimals);

/// <summary>
/// A token transfer into a watched address, as recorded on chain. NotifyIndex tells apart the transfers of one
/// transaction: the notification or log index; -1 for a native-coin transfer read from a block's transaction list;
/// on Solana the position of the receiving account among the transaction's accounts.
/// </summary>
public sealed record TokenTransfer(
    string TxId,
    int NotifyIndex,
    uint BlockIndex,
    long BlockTime,
    string TokenHash,
    string From,
    string To,
    BigInteger Amount);

public sealed record ScannedBlock(uint Index, long Time, IReadOnlyList<TokenTransfer> Transfers);

/// <summary>
/// What the scanner needs from a chain: its tip, the incoming transfers of a block, token metadata and
/// the address format. Block times are Unix milliseconds. Addresses have a canonical form (what is
/// stored and shown) and a key (what notifications and logs are matched on).
/// </summary>
public interface IChainClient
{
    ChainProfile Chain { get; }

    /// <summary>Throws when the node serves a different network than the one configured.</summary>
    Task VerifyNetworkAsync(CancellationToken ct);

    /// <summary>Index of the newest block the node has.</summary>
    Task<uint> GetTipAsync(CancellationToken ct);

    /// <summary>
    /// The time of one block, in Unix milliseconds, or null from a client that cannot tell it with one cheap call.
    /// The listener asks it of the node's newest block alone, to tell a node that is up to date from one that is
    /// still catching up with its chain.
    /// </summary>
    Task<long?> GetBlockTimeAsync(uint index, CancellationToken ct) => Task.FromResult<long?>(null);

    /// <summary>
    /// Turns to another of the configured nodes, so that the next call asks that one first. The listener asks for
    /// it when a node answers and its chain does not move. False from a client that has one node only, or does not
    /// change nodes this way: the caller then goes on with the node it has.
    /// </summary>
    bool UseAnotherNode() => false;

    Task<ScannedBlock> ScanBlockAsync(uint index, IReadOnlySet<string> watchedKeys, IReadOnlySet<string> tokenHashes, CancellationToken ct);

    Task<TokenInfo> GetTokenInfoAsync(string tokenHash, CancellationToken ct);

    bool TryCanonicalizeAddress(string? input, out string canonical, out string key);
}
