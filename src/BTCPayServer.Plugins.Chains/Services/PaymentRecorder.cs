using System.Globalization;
using System.Numerics;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Chains.Payments;
using BTCPayServer.Services.Invoices;
using NeoPaymentWatcher.Chains;

namespace BTCPayServer.Plugins.Chains.Services;

/// <summary>
/// Turns a transfer the listener saw into a BTCPay payment. The token names the payment method; the invoice is the
/// one that holds the address and took it before the transfer's block, or on a chain that matches by reference the
/// one the reference names. The listener only hands over final blocks, so a payment is settled the moment it is
/// recorded: there is no confirmation count to grow and no reorganisation to undo. The amount is counted with the
/// decimals the caller confirms for the token, asked only once the transfer has found its invoice.
/// </summary>
public sealed class PaymentRecorder(
    AddressAllocator allocator,
    InvoiceRepository invoices,
    PaymentMethodHandlerDictionary handlers,
    PaymentService payments,
    EventAggregator events,
    ILogger<PaymentRecorder> logger)
{
    public async Task RecordAsync(ChainDefinition chain, TokenTransfer transfer, Func<PaymentMethodDefinition, Task<int?>> decimalsFor)
    {
        var method = chain.FindByToken(transfer.TokenHash);
        if (method is null)
            return;
        var pmi = chain.PaymentMethodId(method);
        if (!handlers.TryGetValue(pmi, out var handler))
            return;
        var when = DateTimeOffset.FromUnixTimeMilliseconds(transfer.BlockTime);
        if (!AddressRules.TryParseReceiver(chain, transfer.To, out var address, out var key))
            return;
        var invoice = await ResolveInvoice(pmi, address, key, when, transfer);
        if (invoice is null)
            return;

        var id = PaymentId(pmi, transfer);
        if (invoice.GetPayments(false).Any(p => p.Id == id))
            return;
        // Null means the token's decimals could not be confirmed and the caller has given this payment up, in the log.
        if (await decimalsFor(method) is not { } decimals)
            return;

        var details = new ChainPaymentData
        {
            TransactionId = transfer.TxId,
            NotifyIndex = transfer.NotifyIndex,
            BlockIndex = transfer.BlockIndex,
            From = transfer.From,
            To = address,
            ConfirmationCount = chain.FinalityBlocks + 1,
        };
        var data = new PaymentData
        {
            Id = id,
            InvoiceDataId = invoice.Id,
            Amount = ToDecimal(transfer.Amount, decimals),
            Currency = method.Currency,
            Created = when,
            Status = PaymentStatus.Settled,
        }.Set(invoice, handler, details);

        var payment = await payments.AddPayment(data, [transfer.TxId]);
        if (payment is null)
            return;
        logger.LogInformation("{Chain}: {Amount} {Currency} for invoice {Invoice} in block {Block} ({Tx})",
            pmi, data.Amount, method.Currency, invoice.Id, transfer.BlockIndex, transfer.TxId);
        events.Publish(new InvoiceEvent(invoice, InvoiceEvent.ReceivedPayment) { Payment = payment });
        events.Publish(new InvoiceNeedUpdateEvent(invoice.Id));
    }

    /// <summary>
    /// The invoice holding this address, if the transfer falls inside its payment window. A transfer that is left out
    /// is named in the log with the reason: whoever looks for a payment that was not counted finds it there.
    /// </summary>
    async Task<InvoiceEntity?> ResolveInvoice(PaymentMethodId pmi, string address, string key, DateTimeOffset when, TokenTransfer transfer)
    {
        var claim = await allocator.CurrentClaim(pmi, key);
        var invoice = claim is null ? null : await invoices.GetInvoice(claim.InvoiceId);
        var prompt = invoice?.GetPaymentPrompt(pmi);
        if (claim is null || invoice is null || prompt?.Destination is null || !string.Equals(prompt.Destination, address, StringComparison.Ordinal))
        {
            logger.LogInformation("{Chain}: transfer {Tx} to {Address} in block {Block} matches no open invoice; ignored", pmi, transfer.TxId, address, transfer.BlockIndex);
            return null;
        }
        (long After, long Block)? mark = claim.AfterBlock is { } after ? (after, transfer.BlockIndex) : null;
        if (InPaymentWindow(invoice.Status, invoice.InvoiceTime, invoice.MonitoringExpiration, when, claim.Reference is not null, mark))
            return invoice;
        logger.LogInformation("{Chain}: transfer {Tx} to {Address} in block {Block} is not counted for invoice {Invoice}, which holds the address: {Reason}",
            pmi, transfer.TxId, address, transfer.BlockIndex, invoice.Id, WhyNot(invoice.Status, invoice.MonitoringExpiration, when, mark));
        return null;
    }

    /// <summary>
    /// How much older than its invoice a payment's block may be, by the two clocks: the block's time comes from
    /// the chain and the invoice's from the server, and on a server whose clock runs ahead a payment made seconds
    /// after the invoice was created carries an earlier time than the invoice. Without an allowance that payment
    /// is overlooked. The allowance is given only to a claim that carries the mark of its block
    /// (<see cref="InPaymentWindow"/>), which keeps out what the allowance alone would let in.
    /// </summary>
    internal static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Whether a transfer made at <paramref name="when"/> can be the payment of an invoice: not after its payment
    /// window, and, for an invoice that holds a reserved address, not from before the invoice took the address,
    /// because the address may have served an earlier invoice, or received a transfer that was nobody's payment.
    /// Before or after is told in two ways, and a payment passes both.
    /// By blocks: the claim carries the newest block that was there when the address was taken
    /// (<see cref="AddressAllocator.NewestBlockBefore"/>), and only a transfer in a later block counts;
    /// <paramref name="mark"/> holds that block and the transfer's own. No clock is asked for that, so a clock that
    /// is off neither hides a payment nor lets an older transfer pass; but the mark is only as good as the server's
    /// view of the chain was at that moment, and behind a node that had stopped it is a block of long ago.
    /// By time: the block must not be older than the invoice by more than <see cref="ClockTolerance"/>. That holds
    /// when the mark is out of date, and its allowance for the clocks lets in nothing the mark keeps out.
    /// A claim made before the mark was stored has none; it is matched as it was made, by time without an
    /// allowance: the block must not be older than the invoice, to the second. A reference was made for one invoice
    /// alone: what carries it is that invoice's payment, whichever block it is in.
    /// </summary>
    internal static bool InPaymentWindow(InvoiceStatus status, DateTimeOffset invoiceTime, DateTimeOffset monitoringExpiration, DateTimeOffset when, bool byReference,
        (long After, long Block)? mark = null) =>
        AddressAllocator.ShouldReserve(status, monitoringExpiration + AddressAllocator.ReuseGrace, when)
        && (byReference || (mark is { } marked
            ? marked.Block > marked.After && (when + ClockTolerance).ToUnixTimeSeconds() >= invoiceTime.ToUnixTimeSeconds()
            : when.ToUnixTimeSeconds() >= invoiceTime.ToUnixTimeSeconds()));

    /// <summary>Why a transfer to an address an invoice holds is not that invoice's payment (<see cref="InPaymentWindow"/> said no), in words for the log.</summary>
    internal static string WhyNot(InvoiceStatus status, DateTimeOffset monitoringExpiration, DateTimeOffset when, (long After, long Block)? mark)
    {
        if (!AddressAllocator.ShouldReserve(status, monitoringExpiration + AddressAllocator.ReuseGrace, when))
            return status == InvoiceStatus.Expired ? "the invoice expired and is no longer watched" : $"the invoice is {status} and takes no further payment";
        if (mark is { } marked && marked.Block <= marked.After)
            return $"it was on the chain before the invoice took the address, when block {marked.After} was the newest";
        return mark is null ? "its block is older than the invoice" : $"its block is more than {ClockTolerance.TotalMinutes:0} minutes older than the invoice";
    }

    /// <summary>Unique per transfer: the transaction, the notification or log index within it, and the payment method.</summary>
    public static string PaymentId(PaymentMethodId pmi, TokenTransfer transfer) =>
        $"{transfer.TxId}-{transfer.NotifyIndex.ToString(CultureInfo.InvariantCulture)}-{pmi}";

    public static decimal ToDecimal(BigInteger units, int decimals) =>
        decimal.Parse(TokenAmount.Format(units, decimals), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
}
