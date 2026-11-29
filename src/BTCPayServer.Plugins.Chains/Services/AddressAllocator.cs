using System.Collections.Concurrent;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Chains.Solana;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;

namespace BTCPayServer.Plugins.Chains.Services;

/// <summary>
/// Hands each invoice one of the store's addresses. On most chains the address is reserved while the invoice can
/// still be paid, so two open invoices never share one, in whatever currencies of the chain they are paid: a
/// transfer in the wrong currency then finds no invoice instead of somebody else's. An invoice that takes several
/// currencies of a chain shows the same address for each. On a chain that matches payments by reference (Solana)
/// the invoice takes the store's address without reserving it and is found by its reference, so any number of open
/// invoices share the address. A reserved address is not handed on the moment its invoice is paid: it rests for a
/// while after the invoice's last payment, so that a second transfer the same customer sends by mistake does not
/// become the payment of the next invoice. And an address carries a mark from the moment an invoice takes it: the
/// newest block that was there already, so that only a transfer in a later block can pay that invoice. Claims live
/// in BTCPay's settings table, per payment method; reserving runs under one advisory lock per chain.
/// </summary>
public sealed class AddressAllocator(ApplicationDbContextFactory factory)
{
    /// <param name="AfterBlock">
    /// The newest block that was there when the invoice took the address (<see cref="NewestBlockBefore"/>): its
    /// payment is in a later one. Null on a claim made by reference, which needs no such mark, and on a claim from
    /// before the mark was stored.
    /// </param>
    internal sealed record Claim(string StoreId, string InvoiceId, string Address, string Key,
        DateTimeOffset? CreatedAt = null, DateTimeOffset? MonitoringExpiration = null, string? Reference = null, long? AfterBlock = null);

    /// <summary>An expired invoice keeps its address a while longer, so a transfer made just before the deadline is still matched before the address is handed on.</summary>
    internal static readonly TimeSpan ReuseGrace = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How long an address rests after the last payment of the invoice that held it, before another invoice may
    /// take it. An invoice that is paid, or marked by hand after a payment, needs its address no longer, but its
    /// customer may send a second transfer minutes later: a wallet that sends twice, a payment in two parts that
    /// overshoots. While the address rests, that transfer finds no invoice instead of somebody else's. An invoice
    /// that received nothing and was marked by hand gives its address back at once. The rest is counted from the
    /// time of the payment's block to the server's clock, so a difference between the two clocks makes it that
    /// much shorter or longer.
    /// </summary>
    internal TimeSpan RestAfterPayment { get; set; } = ReuseGrace;

    /// <summary>How long after an invoice can no longer be paid its rows are kept, and how often they are swept.</summary>
    internal static readonly TimeSpan SweepAfter = TimeSpan.FromHours(1);
    static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(30);

    readonly ConcurrentDictionary<string, DateTimeOffset> lastSweep = new(StringComparer.Ordinal);

    static string AddressKey(PaymentMethodId pmi, string key) => $"Chains.{pmi}.Address.{key}";
    static string InvoiceKey(PaymentMethodId pmi, string invoiceId) => $"Chains.{pmi}.Invoice.{invoiceId}";
    static string ReferenceKey(PaymentMethodId pmi, string reference) => $"Chains.{pmi}.Reference.{reference}";
    static string Prefix(PaymentMethodId pmi) => $"Chains.{pmi}.Address.";
    static string InvoicePrefix(PaymentMethodId pmi) => $"Chains.{pmi}.Invoice.";
    static string ReferencePrefix(PaymentMethodId pmi) => $"Chains.{pmi}.Reference.";

    /// <summary>
    /// Reserves one of the addresses for the invoice and returns it; null when every one of them is held. Asking
    /// again for the same invoice returns the address it has. <paramref name="newestBlockSeen"/> is the newest
    /// block a node of the chain was last seen to have, if any was: with the listener's checkpoint it makes the
    /// mark the claim carries (<see cref="NewestBlockBefore"/>).
    /// </summary>
    public async Task<string?> Allocate(ChainDefinition chain, PaymentMethodId pmi, string storeId, string invoiceId,
        IEnumerable<string> addresses, DateTimeOffset? createdAt, DateTimeOffset? monitoringExpiration, long? newestBlockSeen)
    {
        ArgumentException.ThrowIfNullOrEmpty(storeId);
        ArgumentException.ThrowIfNullOrEmpty(invoiceId);
        var candidates = new List<(string Address, string Key)>();
        foreach (var address in addresses)
            if (AddressRules.TryNormalize(chain, address, out var canonical, out var key) && candidates.All(c => c.Key != key))
                candidates.Add((canonical, key));
        var others = chain.PaymentMethods.Select(chain.PaymentMethodId).Where(other => other != pmi).ToArray();

        await using var strategyContext = factory.CreateContext();
        return await strategyContext.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var context = factory.CreateContext();
            await using var transaction = await context.Database.BeginTransactionAsync();
            // One lock for the chain, not for the currency: two invoices in different currencies must not take the same address at the same moment.
            var lockKey = $"Chains.Reservations.{chain.Id}";
            await context.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))");

            var invoiceKey = InvoiceKey(pmi, invoiceId);
            var saved = await context.Settings.AsNoTracking().SingleOrDefaultAsync(s => s.Id == invoiceKey);
            if (saved is not null)
            {
                var claim = JsonConvert.DeserializeObject<Claim>(saved.Value)!;
                if (claim.StoreId != storeId)
                    throw new InvalidOperationException("The invoice address belongs to a different store.");
                await transaction.CommitAsync();
                return claim.Address;
            }

            var now = DateTimeOffset.UtcNow;
            await Sweep(context, pmi, now);
            var afterBlock = NewestBlockBefore(chain, await Checkpoint(context, chain), newestBlockSeen);
            var elsewhere = await ClaimsInOtherCurrencies(context, others, candidates.Select(c => c.Key));
            // The address this invoice already has in another currency of the chain comes first, so one invoice shows one address.
            foreach (var (address, key) in candidates.OrderByDescending(c => elsewhere[c.Key].Any(held => held.InvoiceId == invoiceId)))
            {
                var addressKey = AddressKey(pmi, key);
                var existing = await context.Settings.AsNoTracking().SingleOrDefaultAsync(s => s.Id == addressKey);
                if (existing is not null && await IsHeld(context, JsonConvert.DeserializeObject<Claim>(existing.Value)!, now))
                    continue;
                // ... nor is it free while another invoice holds it in another currency. Asked address by address,
                // so a large pool costs no more than the addresses in front of the first free one.
                if (await AnyHeld(context, elsewhere[key].Where(held => held.InvoiceId != invoiceId), now))
                    continue;
                // The invoice may hold this address in another currency of the chain already. Its customer has known
                // the address since then, so the earlier mark counts for this currency too.
                var mark = afterBlock;
                foreach (var held in elsewhere[key].Where(held => held.InvoiceId == invoiceId))
                    mark = EarlierMark(mark, held.AfterBlock);
                var json = JsonConvert.SerializeObject(new Claim(storeId, invoiceId, address, key, createdAt, monitoringExpiration, AfterBlock: mark));
                await context.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "Settings" ("Id", "Value") VALUES ({addressKey}, CAST({json} AS jsonb))
                    ON CONFLICT ("Id") DO UPDATE SET "Value" = EXCLUDED."Value"
                    """);
                await context.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "Settings" ("Id", "Value") VALUES ({invoiceKey}, CAST({json} AS jsonb))
                    """);
                await transaction.CommitAsync();
                return address;
            }
            await transaction.CommitAsync();
            return null;
        });
    }

    /// <summary>
    /// The newest block that was there for certain before an invoice takes its address. The transfer that pays the
    /// invoice is made later, so it is in a later block; a transfer in this block or an earlier one is not its
    /// payment, whenever the listener gets to read it (<see cref="PaymentRecorder.InPaymentWindow"/>). Two things
    /// say which blocks were there: the listener's checkpoint, every block up to which has been read, and the
    /// newest block a node was last seen to have, less the blocks the chain may still replace
    /// (<see cref="ChainDefinition.FinalityBlocks"/>), below which no transfer made from now on can land.
    /// While the two are in step, as they are whenever an invoice is offered, the higher is the mark. Both are a
    /// moment old when they are asked, so the mark can be lower than it could be by the blocks made in that moment:
    /// a transfer in one of those, made seconds before the invoice, still passes for its payment. That is the side
    /// to err on. A mark that is too high would turn the customer's own payment away, so when the two are further
    /// apart than a listener and its node are while invoices are offered, one of them is wrong, a checkpoint
    /// written for another chain or the newest block of a node that is behind or out of place, and the lower is the
    /// mark. Null when neither is known: the invoice is then matched by its time alone.
    /// </summary>
    internal static long? NewestBlockBefore(ChainDefinition chain, long? checkpoint, long? newestBlockSeen)
    {
        if (newestBlockSeen is not { } newest)
            return checkpoint;
        var settled = newest - chain.FinalityBlocks;
        if (checkpoint is not { } read)
            return settled;
        return ChainPosition.InStep(read, newest, chain.SyncTolerance) ? Math.Max(read, settled) : Math.Min(read, settled);
    }

    /// <summary>
    /// The mark of a claim on an address its invoice already holds in another currency of the chain: the earlier of
    /// the two. A checkout may take its payment methods one by one, and the customer sees the address with the
    /// first: a transfer in the second currency can be on the chain before that currency's claim is made, and it is
    /// still this invoice's payment. None when either has none: the invoice is then matched by its time in this
    /// currency as in the other.
    /// </summary>
    internal static long? EarlierMark(long? mark, long? held) =>
        mark is { } later && held is { } earlier ? Math.Min(later, earlier) : null;

    /// <summary>Where the chain's listener stands, as its row says; null before its first turn.</summary>
    static async Task<long?> Checkpoint(ApplicationDbContext context, ChainDefinition chain)
    {
        var id = ChainStateStore.ListenerStateKey(chain);
        var row = await context.Settings.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id);
        return row is null ? null : JsonConvert.DeserializeObject<ListenerState>(row.Value)?.LastBlockIndex;
    }

    /// <summary>
    /// For a chain that matches payments by reference: the invoice takes the store's first address without reserving
    /// it and gets a reference of its own, under which the payment is found. Null when the store has no valid address.
    /// Asking again for the same invoice returns what it was given.
    /// </summary>
    public async Task<(string Address, string Reference)?> AllocateShared(ChainDefinition chain, PaymentMethodId pmi, string storeId, string invoiceId,
        IEnumerable<string> addresses, Func<string> newReference, DateTimeOffset? createdAt, DateTimeOffset? monitoringExpiration)
    {
        ArgumentException.ThrowIfNullOrEmpty(storeId);
        ArgumentException.ThrowIfNullOrEmpty(invoiceId);
        string? shared = null;
        foreach (var address in addresses)
        {
            if (AddressRules.TryNormalize(chain, address, out var canonical, out _))
            {
                shared = canonical;
                break;
            }
        }
        if (shared is null)
            return null;

        await using var strategyContext = factory.CreateContext();
        var given = await strategyContext.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var context = factory.CreateContext();
            await using var transaction = await context.Database.BeginTransactionAsync();
            var lockKey = $"Chains.Reservations.{pmi}";
            await context.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))");

            var invoiceKey = InvoiceKey(pmi, invoiceId);
            var saved = await context.Settings.AsNoTracking().SingleOrDefaultAsync(s => s.Id == invoiceKey);
            if (saved is not null)
            {
                var earlier = JsonConvert.DeserializeObject<Claim>(saved.Value)!;
                if (earlier.StoreId != storeId)
                    throw new InvalidOperationException("The invoice address belongs to a different store.");
                if (earlier.Reference is null)
                    throw new InvalidOperationException("The invoice reserved an address of its own before; it cannot share one now.");
                await transaction.CommitAsync();
                return earlier;
            }

            var now = DateTimeOffset.UtcNow;
            await Sweep(context, pmi, now);
            var reference = newReference();
            var claim = new Claim(storeId, invoiceId, shared, SolanaAddress.SharedKey(shared, reference), createdAt, monitoringExpiration ?? now.AddDays(1), reference);
            var json = JsonConvert.SerializeObject(claim);
            var referenceKey = ReferenceKey(pmi, reference);
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "Settings" ("Id", "Value") VALUES ({referenceKey}, CAST({json} AS jsonb))
                """);
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "Settings" ("Id", "Value") VALUES ({invoiceKey}, CAST({json} AS jsonb))
                """);
            await transaction.CommitAsync();
            return claim;
        });
        return (given.Address, given.Reference!);
    }

    /// <summary>The claims the chain's other currencies keep on these addresses, by address key, read in one query; no invoice is looked at yet.</summary>
    static async Task<ILookup<string, Claim>> ClaimsInOtherCurrencies(ApplicationDbContext context, PaymentMethodId[] others, IEnumerable<string> keys)
    {
        var ids = keys.SelectMany(key => others.Select(other => AddressKey(other, key))).ToArray();
        var claims = new List<Claim>();
        if (ids.Length > 0)
        {
            foreach (var row in await context.Settings.AsNoTracking().Where(s => ids.Contains(s.Id)).ToArrayAsync())
                claims.Add(JsonConvert.DeserializeObject<Claim>(row.Value)!);
        }
        return claims.ToLookup(claim => claim.Key, StringComparer.Ordinal);
    }

    async Task<bool> AnyHeld(ApplicationDbContext context, IEnumerable<Claim> claims, DateTimeOffset now)
    {
        foreach (var claim in claims)
            if (await IsHeld(context, claim, now))
                return true;
        return false;
    }

    /// <summary>The addresses of this store's pool that an invoice holds right now, in any currency of the chain: one that can still be paid, or one whose address rests after its last payment.</summary>
    public async Task<HashSet<string>> GetUsedAddresses(ChainDefinition chain, IEnumerable<string> addresses)
    {
        var keys = new Dictionary<string, string>();
        foreach (var address in addresses)
            if (AddressRules.TryNormalize(chain, address, out var canonical, out var key))
                foreach (var method in chain.PaymentMethods)
                    keys[AddressKey(chain.PaymentMethodId(method), key)] = canonical;
        var used = new HashSet<string>(StringComparer.Ordinal);
        if (keys.Count == 0)
            return used;
        await using var context = factory.CreateContext();
        var ids = keys.Keys.ToArray();
        var rows = await context.Settings.AsNoTracking().Where(s => ids.Contains(s.Id)).ToArrayAsync();
        var now = DateTimeOffset.UtcNow;
        // One invoice that holds it is enough to call an address used: its other currencies are not asked about then.
        foreach (var claims in rows.GroupBy(row => keys[row.Id], row => JsonConvert.DeserializeObject<Claim>(row.Value)!))
        {
            if (await AnyHeld(context, claims, now))
                used.Add(claims.Key);
        }
        return used;
    }

    /// <summary>
    /// The claims of this payment method whose invoice can still be paid, reserved addresses and references alike:
    /// what the listener watches. A claim's row outlives its invoice (a reserved address keeps its row until the
    /// next invoice takes it), so the rows alone would keep a chain being read for good.
    /// </summary>
    internal async Task<Claim[]> OpenClaims(PaymentMethodId pmi)
    {
        await using var context = factory.CreateContext();
        var prefix = Prefix(pmi);
        var references = ReferencePrefix(pmi);
        var rows = await context.Settings.AsNoTracking().Where(s => s.Id.StartsWith(prefix) || s.Id.StartsWith(references)).ToArrayAsync();
        if (rows.Length == 0)
            return [];
        var claims = rows.Select(row => JsonConvert.DeserializeObject<Claim>(row.Value)!).ToArray();
        var ids = claims.Select(c => c.InvoiceId).Distinct().ToArray();
        // The status column and the time stored with the claim decide; the invoice itself is not loaded.
        var statuses = await context.Invoices.AsNoTracking().Where(i => ids.Contains(i.Id)).Select(i => new { i.Id, i.Status }).ToDictionaryAsync(i => i.Id, i => i.Status);
        var now = DateTimeOffset.UtcNow;
        var open = new List<Claim>();
        foreach (var claim in claims)
        {
            var saved = statuses.TryGetValue(claim.InvoiceId, out var status);
            if (IsOpen(claim.MonitoringExpiration, saved, status, now) ?? await IsReserved(context, claim, now))
                open.Add(claim);
        }
        return open.ToArray();
    }

    /// <summary>
    /// Whether an invoice can still be paid, told from its status column and the end of its payment window as the
    /// claim remembers it. Null when those two do not say (a claim from before the time was stored, a status this
    /// version does not know): then the invoice itself is asked. An invoice that is not saved yet holds its claim
    /// until its window would have closed.
    /// </summary>
    internal static bool? IsOpen(DateTimeOffset? monitoringExpiration, bool saved, string? status, DateTimeOffset now)
    {
        if (!saved)
            return monitoringExpiration is null || monitoringExpiration > now;
        if (monitoringExpiration is { } expiration && Enum.TryParse<InvoiceStatus>(status, ignoreCase: true, out var known) && Enum.IsDefined(known))
            return ShouldReserve(known, expiration + ReuseGrace, now);
        return null;
    }

    internal async Task<Claim?> CurrentClaim(PaymentMethodId pmi, string key)
    {
        await using var context = factory.CreateContext();
        var id = SolanaAddress.TrySplitSharedKey(key, out _, out var reference) ? ReferenceKey(pmi, reference) : AddressKey(pmi, key);
        var row = await context.Settings.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id);
        return row is null ? null : JsonConvert.DeserializeObject<Claim>(row.Value);
    }

    /// <summary>
    /// Removes the rows of invoices that can no longer be paid: one row per invoice, and one per reference. A reserved
    /// address needs no sweep, because its row is overwritten when the next invoice takes the address.
    /// </summary>
    async Task Sweep(ApplicationDbContext context, PaymentMethodId pmi, DateTimeOffset now)
    {
        var id = pmi.ToString();
        if (lastSweep.TryGetValue(id, out var last) && now - last < SweepInterval)
            return;
        lastSweep[id] = now;
        var invoices = InvoicePrefix(pmi);
        var references = ReferencePrefix(pmi);
        var cutoff = now - ReuseGrace - SweepAfter;
        // CASE fixes the order of evaluation: the time is read only from rows that are ours and carry one.
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM "Settings"
            WHERE CASE
                WHEN (starts_with("Id", {invoices}) OR starts_with("Id", {references})) AND ("Value"->>'MonitoringExpiration') IS NOT NULL
                THEN ("Value"->>'MonitoringExpiration')::timestamptz < {cutoff}
                ELSE FALSE
            END
            """);
    }

    /// <summary>
    /// Whether an address is not to be handed to another invoice yet: the invoice that holds it can still be paid,
    /// or was paid so recently that the address rests. The listener does not ask this: it watches an address only
    /// while its invoice can still be paid (<see cref="OpenClaims"/>).
    /// </summary>
    async Task<bool> IsHeld(ApplicationDbContext context, Claim claim, DateTimeOffset now) =>
        await IsReserved(context, claim, now) || await Rests(context, claim.InvoiceId, now);

    /// <summary>Whether the invoice received a payment, in any of its currencies, less than <see cref="RestAfterPayment"/> ago.</summary>
    async Task<bool> Rests(ApplicationDbContext context, string invoiceId, DateTimeOffset now)
    {
        if (RestAfterPayment <= TimeSpan.Zero)
            return false;
        var paid = await context.Payments.AsNoTracking().Where(p => p.InvoiceDataId == invoiceId).Select(p => p.Created).ToListAsync();
        return StillRests(paid.Max(), RestAfterPayment, now);
    }

    /// <summary>An address rests from its invoice's last payment for the given time; an invoice without a payment holds nothing back.</summary>
    internal static bool StillRests(DateTimeOffset? lastPayment, TimeSpan rest, DateTimeOffset now) =>
        lastPayment is { } last && last + rest > now;

    static async Task<bool> IsReserved(ApplicationDbContext context, Claim claim, DateTimeOffset now)
    {
        var invoice = await context.Invoices.AsNoTracking().SingleOrDefaultAsync(i => i.Id == claim.InvoiceId);
        if (invoice is null)
            return claim.MonitoringExpiration is null || claim.MonitoringExpiration > now;
        var entity = invoice.GetBlob();
        return ShouldReserve(entity.Status, entity.MonitoringExpiration + ReuseGrace, now);
    }

    internal static bool ShouldReserve(InvoiceStatus status, DateTimeOffset monitoringExpiration, DateTimeOffset now) =>
        status is InvoiceStatus.New or InvoiceStatus.Processing ||
        status == InvoiceStatus.Expired && monitoringExpiration > now;
}
