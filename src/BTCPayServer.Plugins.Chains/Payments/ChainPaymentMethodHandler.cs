using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Chains.Services;
using BTCPayServer.Plugins.Chains.Solana;
using BTCPayServer.Services.Rates;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Chains.Payments;

/// <summary>What the views need from any handler of this family, whichever plugin registered it.</summary>
public interface IChainPaymentMethodHandler : IPaymentMethodHandler
{
    string PluginId { get; }
    ChainDefinition Chain { get; }
    PaymentMethodDefinition Method { get; }
    new ChainPaymentData ParsePaymentDetails(JToken details);
}

public class ChainPaymentMethodHandler<TPlugin>(
    ChainPluginContext<TPlugin> pluginContext,
    ChainDefinition chain,
    PaymentMethodDefinition method,
    ChainRpcProvider<TPlugin> rpc,
    AddressAllocator allocator) : IChainPaymentMethodHandler where TPlugin : class
{
    /// <summary>How long an invoice being created waits for the chain to confirm a token's decimals, the first time it is asked.</summary>
    static readonly TimeSpan TokenCheckDeadline = TimeSpan.FromSeconds(10);

    public JsonSerializer Serializer { get; } = BlobSerializer.CreateSerializer().Serializer;

    public PaymentMethodId PaymentMethodId { get; } = chain.PaymentMethodId(method);

    public string PluginId { get; } = pluginContext.PluginId;

    public ChainDefinition Chain { get; } = chain;

    public PaymentMethodDefinition Method { get; } = method;

    public Task BeforeFetchingRates(PaymentMethodContext context)
    {
        context.Prompt.Currency = Method.Currency;
        context.Prompt.Divisibility = Method.Divisibility;
        context.Prompt.RateDivisibility = null;
        return Task.CompletedTask;
    }

    public async Task ConfigurePrompt(PaymentMethodContext context)
    {
        if (!rpc.IsAvailable(Chain.Id))
            throw new PaymentMethodUnavailableException($"The {Chain.DisplayName} node is not available or the listener is behind.");
        // A token whose contract a setting named is offered only once the chain has confirmed its decimals.
        var token = await rpc.CheckTokenAsync(Chain, Method, TokenCheckDeadline);
        if (!token.Verified)
            throw new PaymentMethodUnavailableException(token.Problem);
        var config = ParsePaymentMethodConfig(context.PaymentMethodConfig);
        string address;
        string? reference = null;
        if (SharesAddresses(Chain, config.PaymentLinkFormat))
        {
            // The wallet link carries a reference, so the payment names its invoice and nothing has to be reserved.
            (address, reference) = await allocator.AllocateShared(Chain, PaymentMethodId, context.Store.Id, context.InvoiceEntity.Id, config.Addresses,
                                       SolanaAddress.NewReference, context.InvoiceEntity.InvoiceTime, context.InvoiceEntity.MonitoringExpiration)
                                   ?? throw new PaymentMethodUnavailableException($"This store has no {Method.DisplayName} address.");
        }
        else
        {
            // The claim is marked with the newest block the server knows of: only a transfer in a later block pays this invoice.
            address = await allocator.Allocate(Chain, PaymentMethodId, context.Store.Id, context.InvoiceEntity.Id, config.Addresses,
                          context.InvoiceEntity.InvoiceTime, context.InvoiceEntity.MonitoringExpiration, rpc.NewestBlockSeen(Chain.Id))
                      ?? throw new PaymentMethodUnavailableException(
                          $"Every {Method.DisplayName} address of this store is held by an open invoice or rests after a payment. Add addresses, or wait for one to free up.");
        }
        context.Prompt.Destination = address;
        context.Prompt.PaymentMethodFee = 0;
        context.Prompt.Details = JObject.FromObject(new ChainPaymentPromptDetails { PaymentLinkFormat = config.PaymentLinkFormat, Reference = reference }, Serializer);
    }

    /// <summary>
    /// Open invoices share an address when the chain matches payments by reference and the store hands out the wallet
    /// link that carries one. With the bare address as link no wallet can add a reference, so each invoice reserves
    /// an address of its own, as on the other chains.
    /// </summary>
    public static bool SharesAddresses(ChainDefinition chain, PaymentLinkFormat format) =>
        chain.MatchesByReference && format == PaymentLinkFormat.Standard;

    /// <summary>Every address must be well formed and, where the chain can say so, able to receive this method.</summary>
    public async Task ValidatePaymentMethodConfig(PaymentMethodConfigValidationContext validationContext)
    {
        var config = ParsePaymentMethodConfig(validationContext.Config);
        if (!AddressRules.TryNormalizeAll(Chain, config.Addresses, out var normalized, out var error))
        {
            validationContext.ModelState.AddModelError(nameof(config.Addresses), error!);
        }
        else
        {
            config.Addresses = normalized;
            if (await DestinationChecks.FirstProblemAsync(rpc.GetClient(Chain.Id), normalized, Method, CancellationToken.None) is { } problem)
                validationContext.ModelState.AddModelError(nameof(config.Addresses), problem);
            // A configured token whose decimals differ from the chain's takes no addresses. One the node cannot answer
            // for right now does, because the node's health must not block the merchant; its invoices wait for the answer.
            else if (normalized.Length > 0
                     && await rpc.CheckTokenAsync(Chain, Method, TokenCheckDeadline) is { State: TokenCheckState.Mismatch, Problem: { } mismatch })
                validationContext.ModelState.AddModelError(nameof(config.Addresses), mismatch);
        }
        if (!Enum.IsDefined(config.PaymentLinkFormat))
            validationContext.ModelState.AddModelError(nameof(config.PaymentLinkFormat), "Unknown payment link format.");
        var previous = validationContext.PreviousConfig is null ? null : ParsePaymentMethodConfig(validationContext.PreviousConfig);
        config.PreserveActivationFrom(previous);
        validationContext.Config = JToken.FromObject(config, Serializer);
    }

    object IPaymentMethodHandler.ParsePaymentMethodConfig(JToken config) => ParsePaymentMethodConfig(config);

    object IPaymentMethodHandler.ParsePaymentPromptDetails(JToken details) => ParsePaymentPromptDetails(details);

    object IPaymentMethodHandler.ParsePaymentDetails(JToken details) => ParsePaymentDetails(details);

    public ChainPaymentMethodConfig ParsePaymentMethodConfig(JToken config) =>
        config.ToObject<ChainPaymentMethodConfig>(Serializer) ?? throw new FormatException($"Invalid {nameof(ChainPaymentMethodConfig)}");

    public ChainPaymentPromptDetails ParsePaymentPromptDetails(JToken details) =>
        details.ToObject<ChainPaymentPromptDetails>(Serializer) ?? new ChainPaymentPromptDetails();

    public ChainPaymentData ParsePaymentDetails(JToken details) =>
        details.ToObject<ChainPaymentData>(Serializer) ?? throw new FormatException($"Invalid {nameof(ChainPaymentData)}");
}
