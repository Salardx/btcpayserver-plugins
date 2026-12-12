using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using BTCPayServer.Plugins.Tests.Host;
using NeoPaymentWatcher.Neo;
using NeoPaymentWatcher.Services;

namespace DemoHost;

/// <summary>
/// The fake Neo N3 chain of <c>DEMO_FAKE_NEO=1</c>: the host test's node (<c>tests/BTCPayServer.Plugins.Tests/Host/FakeNeoNode.cs</c>)
/// with a block every three seconds, as on Neo N3, and a control address beside it. <c>POST /neo/transfer</c> with
/// <c>{"to": "N...", "amount": "1.5", "asset": "GAS"}</c> puts a transfer of GAS or NEO to that address into a new block
/// and answers <c>{"txid": "0x...", "block": 123}</c>. Nobody signs on this chain, so there is no key: the sender is an
/// address from neo-go's published test keys.
/// </summary>
internal sealed class FakeNeoChain : IAsyncDisposable
{
    const string Sender = "NPTmAHDxo6Pkyic8Nvu3kwyXoYJCvcCB6i";
    static readonly TimeSpan BlockTime = TimeSpan.FromSeconds(3);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { NumberHandling = JsonNumberHandling.AllowReadingFromString };

    readonly FakeNeoNode node = new();
    readonly HttpListener listener = new();
    readonly Timer blocks;
    readonly Task worker;

    /// <summary>The JSON-RPC address the plugin reads the chain from.</summary>
    public string NodeUrl => node.Url;

    /// <summary>The control address: <c>neo/transfer</c> under it makes a payment.</summary>
    public string ControlUrl { get; }

    public FakeNeoChain(int controlPort)
    {
        ControlUrl = $"http://127.0.0.1:{controlPort}/";
        listener.Prefixes.Add(ControlUrl);
        listener.Start();
        blocks = new Timer(_ => node.AddBlock(), null, BlockTime, BlockTime);
        worker = Serve();
    }

    async Task Serve()
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch (Exception) when (!listener.IsListening)
            {
                break;
            }
            catch (Exception e)
            {
                // A failed accept while the listener still runs: wait a moment and take the next request.
                Console.Error.WriteLine($"Fake Neo N3 chain: {e.Message}");
                await Task.Delay(TimeSpan.FromSeconds(1));
                continue;
            }
            try
            {
                var (status, reply) = await Answer(context.Request);
                context.Response.StatusCode = status;
                context.Response.ContentType = "application/json";
                await JsonSerializer.SerializeAsync(context.Response.OutputStream, reply, Json);
                context.Response.Close();
            }
            catch (Exception e)
            {
                // One request that fails, or a client that hangs up, must not end the loop: the next payment still comes.
                Console.Error.WriteLine($"Fake Neo N3 chain: {context.Request.HttpMethod} {context.Request.RawUrl}: {e.Message}");
                context.Response.Abort();
            }
        }
    }

    async Task<(int Status, object Reply)> Answer(HttpListenerRequest request)
    {
        if (request.HttpMethod != "POST" || request.Url?.AbsolutePath != "/neo/transfer")
            return (404, new { error = "POST /neo/transfer with {\"to\": \"N...\", \"amount\": \"1.5\", \"asset\": \"GAS\" or \"NEO\"}" });
        Transfer? transfer;
        try
        {
            transfer = await JsonSerializer.DeserializeAsync<Transfer>(request.InputStream, Json);
        }
        catch (JsonException e)
        {
            return (400, new { error = e.Message });
        }
        if (transfer?.To is not { } to || !NeoAddress.TryGetScriptHash(to, out _))
            return (400, new { error = "\"to\" must be a Neo N3 address" });
        (string Contract, int Decimals)? asset = transfer.Asset?.ToUpperInvariant() switch
        {
            null or "GAS" => (TokenRegistry.GasHash, 8),
            "NEO" => (TokenRegistry.NeoHash, 0),
            _ => null,
        };
        if (asset is not { } token)
            return (400, new { error = "\"asset\" is GAS or NEO" });
        var scale = 1m;
        for (var i = 0; i < token.Decimals; i++)
            scale *= 10;
        if (transfer.Amount <= 0 || transfer.Amount > long.MaxValue / scale || transfer.Amount * scale != decimal.Truncate(transfer.Amount * scale))
            return (400, new { error = $"\"amount\" must be positive, with at most {token.Decimals} decimals" });
        var block = node.AddBlock(out var txId, Sender, to, (long)(transfer.Amount * scale), contract: token.Contract);
        return (200, new { txid = txId, block });
    }

    sealed record Transfer(string? To, decimal Amount, string? Asset);

    public async ValueTask DisposeAsync()
    {
        await blocks.DisposeAsync();
        listener.Stop();
        listener.Close();
        try
        {
            await worker.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception)
        {
            // The accept loop ends with the listener; nothing else to release.
        }
        await node.DisposeAsync();
    }
}
