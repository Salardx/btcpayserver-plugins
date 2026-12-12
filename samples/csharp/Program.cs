// Neo payments through BTCPay Server's Greenfield API, in C#: create an invoice in GAS or NEO, learn that it is paid
// (by asking, or from the store's webhook), and read the payment back. Nothing beyond .NET itself.
//
// Settings, from the environment:
//   BTCPAY_URL              the server, for example https://btcpay.example.com
//   BTCPAY_API_KEY          an API key that may create and view the store's invoices
//   BTCPAY_STORE_ID         the store
//   BTCPAY_WEBHOOK_SECRET   listen only: the secret of the store's webhook that points here
//
// Commands; each prints one JSON object per line:
//   dotnet run -- create <amount> <currency> [payment method] [order id]
//       An invoice that offers one payment method: GAS-NEO by default, NEO-NEO when the currency is NEO.
//   dotnet run -- wait <invoice id> [seconds]
//       Asks every three seconds until the invoice is settled, expired or invalid (600 seconds at most by default),
//       then lists its payments. Exits with 0 when it is settled.
//   dotnet run -- listen <port>
//       Receives the store's webhooks on http://127.0.0.1:<port>/, checks each signature, and on InvoiceSettled asks
//       the API for the invoice before the order would be fulfilled.
//
// The whole flow is in ../README.md.
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

try
{
    return args switch
    {
        ["create", var amount, var currency, .. var rest] =>
            await Create(amount, currency, rest.Length > 0 ? rest[0] : DefaultMethod(currency), rest.Length > 1 ? rest[1] : null),
        ["wait", var invoiceId] => await Wait(invoiceId, 600),
        ["wait", var invoiceId, var text] when Whole(text) is { } seconds => await Wait(invoiceId, seconds),
        ["listen", var text] when Whole(text) is int port and >= 1 and <= 65535 => await Listen(port),
        _ => Usage(),
    };
}
catch (Exception e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}

// Seconds and ports are whole numbers (a port from 1 to 65535); anything else is a usage error.
static int? Whole(string text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

static string DefaultMethod(string currency) =>
    currency.Equals("NEO", StringComparison.OrdinalIgnoreCase) ? "NEO-NEO" : "GAS-NEO";

static async Task<int> Create(string amount, string currency, string paymentMethod, string? orderId)
{
    // One payment method on the invoice. lazyPaymentMethods false makes BTCPay Server give the invoice its Neo address
    // now, so the address and the amount can be read back at once.
    var invoice = await Greenfield(HttpMethod.Post, "/invoices", new
    {
        amount,
        currency,
        metadata = new { orderId = orderId ?? $"order-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}" },
        checkout = new { paymentMethods = new[] { paymentMethod }, lazyPaymentMethods = false, expirationMinutes = 30 },
    });
    var invoiceId = Text(invoice["id"]) ?? throw new GreenfieldException("The invoice came back without an id.");
    var prompt = (await Greenfield(HttpMethod.Get, $"/invoices/{Uri.EscapeDataString(invoiceId)}/payment-methods")).AsArray()
        .FirstOrDefault(method => Text(method?["paymentMethodId"]) == paymentMethod)
        ?? throw new GreenfieldException(
            $"Invoice {invoiceId} came without {paymentMethod}: every address of the payment method may be held by an open invoice or rest after a payment. Add addresses to it.");
    // What a shop shows instead of redirecting to checkoutLink: the address, the amount and the payment link (a QR code).
    Print(new
    {
        invoiceId,
        checkoutLink = Text(invoice["checkoutLink"]),
        paymentMethodId = paymentMethod,
        destination = Text(prompt["destination"]),
        amount = Text(prompt["due"]),
        paymentLink = Text(prompt["paymentLink"]),
    });
    return 0;
}

static async Task<int> Wait(string invoiceId, int seconds)
{
    var path = $"/invoices/{Uri.EscapeDataString(invoiceId)}";
    var deadline = DateTimeOffset.UtcNow.AddSeconds(seconds);
    string status;
    while (true)
    {
        // New until the transfer is found. Neo blocks are final, so a payment in full settles the invoice at once.
        status = Text((await Greenfield(HttpMethod.Get, path))["status"]) ?? "";
        if (status is "Settled" or "Expired" or "Invalid" || DateTimeOffset.UtcNow >= deadline)
            break;
        await Task.Delay(TimeSpan.FromSeconds(3));
    }
    var payments = new List<object>();
    foreach (var method in (await Greenfield(HttpMethod.Get, $"{path}/payment-methods")).AsArray())
    {
        foreach (var payment in method?["payments"]?.AsArray() ?? new JsonArray())
        {
            // A Neo payment's id is "<transaction hash>-<index of the transfer in it>-<payment method>"; the index can be -1.
            var id = Text(payment?["id"]) ?? "";
            payments.Add(new
            {
                paymentMethodId = Text(method?["paymentMethodId"]),
                transaction = id.Split('-')[0],
                value = Text(payment?["value"]),
                status = Text(payment?["status"]),
            });
        }
    }
    Print(new { invoiceId, status, payments });
    return status == "Settled" ? 0 : 1;
}

static async Task<int> Listen(int port)
{
    var secret = Setting("BTCPAY_WEBHOOK_SECRET");
    var builder = WebApplication.CreateSlimBuilder();
    builder.Logging.ClearProviders();
    var app = builder.Build();
    app.Urls.Add($"http://127.0.0.1:{port}");
    app.MapPost("/", async (HttpRequest request) =>
    {
        try
        {
            // The signature covers the raw body: check it before parsing.
            using var buffer = new MemoryStream();
            await request.Body.CopyToAsync(buffer);
            var body = buffer.ToArray();
            // BTCPay Server signs each delivery: "BTCPay-Sig: sha256=<HMAC-SHA256 of the body with the webhook's secret, in hex>".
            if (!SignatureMatches(body, request.Headers["BTCPay-Sig"].ToString(), secret))
            {
                Print(new { signature = "invalid" });
                return Results.Unauthorized();
            }
            var delivery = JsonNode.Parse(body);
            var type = Text(delivery?["type"]);
            var invoiceId = Text(delivery?["invoiceId"]);
            var deliveryId = Text(delivery?["deliveryId"]);
            if (type == "InvoiceSettled" && invoiceId is not null)
            {
                // The message says the invoice is settled; the API confirms it before the order is fulfilled. Fulfil each
                // order once: a message can come twice.
                var invoice = await Greenfield(HttpMethod.Get, $"/invoices/{Uri.EscapeDataString(invoiceId)}");
                Print(new
                {
                    @event = type,
                    invoiceId,
                    deliveryId,
                    signature = "valid",
                    invoiceStatus = Text(invoice["status"]),
                    orderId = Text(invoice["metadata"]?["orderId"]),
                });
            }
            else
            {
                Print(new { @event = type, invoiceId, deliveryId, signature = "valid" });
            }
            return Results.Ok();
        }
        catch (Exception e)
        {
            // A 5xx answer asks BTCPay Server to deliver the message again later (if the webhook's automatic redelivery is on).
            Console.Error.WriteLine(e.Message);
            return Results.StatusCode(StatusCodes.Status500InternalServerError);
        }
    });
    await app.StartAsync();
    Print(new { listening = $"http://127.0.0.1:{port}/" });
    await app.WaitForShutdownAsync();
    return 0;
}

static bool SignatureMatches(byte[] body, string header, string secret)
{
    const string prefix = "sha256=";
    if (!header.StartsWith(prefix, StringComparison.Ordinal))
        return false;
    byte[] signature;
    try
    {
        signature = Convert.FromHexString(header.AsSpan(prefix.Length));
    }
    catch (FormatException)
    {
        return false;
    }
    return CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body), signature);
}

static string Setting(string name) =>
    Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : throw new GreenfieldException($"Set {name}.");

static async Task<JsonNode> Greenfield(HttpMethod method, string path, object? body = null)
{
    var url = $"{Setting("BTCPAY_URL").TrimEnd('/')}/api/v1/stores/{Uri.EscapeDataString(Setting("BTCPAY_STORE_ID"))}{path}";
    using var request = new HttpRequestMessage(method, url);
    request.Headers.Authorization = new AuthenticationHeaderValue("token", Setting("BTCPAY_API_KEY"));
    if (body is not null)
        request.Content = JsonContent.Create(body);
    using var response = await Http.Client.SendAsync(request);
    var text = await response.Content.ReadAsStringAsync();
    if (!response.IsSuccessStatusCode)
        throw new GreenfieldException($"{method} {path}: HTTP {(int)response.StatusCode} {text}");
    return JsonNode.Parse(text) ?? throw new GreenfieldException($"{method} {path}: an empty answer");
}

/// <summary>A JSON value as text. Greenfield writes amounts as strings ("1.5"), so they keep every decimal.</summary>
static string? Text(JsonNode? node) => node is JsonValue value
    ? value.GetValueKind() switch
    {
        JsonValueKind.String => value.GetValue<string>(),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.ToJsonString(),
        _ => null,
    }
    : null;

static void Print(object value) => Console.WriteLine(JsonSerializer.Serialize(value, Output.Json));

static int Usage()
{
    Console.Error.WriteLine("""
        usage: dotnet run -- create <amount> <currency> [payment method] [order id]
               dotnet run -- wait <invoice id> [seconds]
               dotnet run -- listen <port>
        """);
    return 2;
}

static class Http
{
    public static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(30) };
}

static class Output
{
    // For the console, not for HTML: a payment link prints with its "&" as it is, as in the JavaScript and PHP samples.
    public static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}

sealed class GreenfieldException(string message) : Exception(message);
