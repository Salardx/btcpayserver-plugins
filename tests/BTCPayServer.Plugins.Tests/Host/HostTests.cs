using System.Numerics;
using BTCPayServer.Client;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Hosting;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Arc;
using BTCPayServer.Plugins.Avalanche;
using BTCPayServer.Plugins.BNBChain;
using BTCPayServer.Plugins.Chains.Services;
using BTCPayServer.Plugins.Chains.Solana;
using BTCPayServer.Plugins.Flare;
using BTCPayServer.Plugins.IoTeX;
using BTCPayServer.Plugins.NEAR;
using BTCPayServer.Plugins.Neo;
using BTCPayServer.Plugins.Solana;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NeoPaymentWatcher.Services;
using Newtonsoft.Json.Linq;
using Npgsql;

namespace BTCPayServer.Plugins.Tests.Host;

/// <summary>
/// Runs BTCPay Server in-process with all eight plugins loaded, a fresh PostgreSQL database and fake nodes, and takes
/// invoices from creation to settlement on Neo N3 (GAS, NEO in whole units, and NEP-17 tokens named in NEO_TOKENS),
/// Neo X (GAS, and an ERC-20 token named in NEOX_TOKENS), BNB Smart Chain (native BNB and a BEP-20 token), NEAR (NEAR
/// and USDC), Arc (USDC, the chain's coin), Avalanche (USDC), Flare (FLR priced by the FTSO), IoTeX (IOTX) and Solana (SOL and
/// USDC, by Solana Pay reference and by reserved address; its pay page hands out the unsigned transfer a browser wallet signs).
/// It also opens the Neo plugin's store and server pages as a signed-in administrator, so a page that fails to render fails the test.
/// Needs <c>NEO_TEST_POSTGRES</c> (a connection string whose user may create databases); without it the test is skipped.
/// </summary>
public class HostTests
{
    const string Payer = "NWf1NLqnUEe55eq4TW3V1DwUhhhzJfrDTe";
    static readonly string[] NeoPool = ["NQGp42c1jC2Uom7bpLRsMseSSNk2A6vx2x", "NiD9ny9tc3e7BQMtbwexKbGK7caxMQ7v3p"];
    static readonly string[] NeoXPool = ["0xd2dd7b597fd2435b6db61ddf48544fd931e6869f", "0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAed"];
    static readonly string[] BscPool = ["0x2222222222222222222222222222222222222222", "0x3333333333333333333333333333333333333333"];
    const string EvmPayer = "0x62b6e27213824c6a2b983c018377d9bd0fdc5e17";
    const string Usdt = "0x55d398326f99059ff775485246999027b3197955";
    /// <summary>Tokens the operator of this server names in NEO_TOKENS: two dollar tokens with the decimals their contracts have, one token with too few.</summary>
    const string NeoToken = "0xf0151f528127558851b39c2cd8aa47da7418ab28";
    const string NeoSecondToken = "0x3333333333333333333333333333333333333333";
    const string NeoTokenWithWrongDecimals = "0x1005d400bcc2a56b7352f09e273be3f9933a5fb1";
    /// <summary>A dollar token on Neo X, named in NEOX_TOKENS and priced at one dollar.</summary>
    const string NeoXDollar = "0xcccccccccccccccccccccccccccccccccccccccc";
    static readonly string[] NearPool = ["shop.testnet", "pay2.shop.testnet"];
    const string NearPayer = "alice.testnet";
    static readonly BigInteger OneNear = BigInteger.Pow(10, 24);
    static readonly string[] ArcPool = ["0x4444444444444444444444444444444444444444", "0x5555555555555555555555555555555555555555"];
    static readonly string[] AvalanchePool = ["0x6666666666666666666666666666666666666666", "0x7777777777777777777777777777777777777777"];
    static readonly string[] FlarePool = ["0x8888888888888888888888888888888888888888", "0x9999999999999999999999999999999999999999"];
    static readonly string[] IoTeXPool = ["0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "0xbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"];
    /// <summary>A smart account's entry point: a contract that moves the payer's USDC on Arc, so the transaction carries no value of its own.</summary>
    const string EntryPoint = "0x5ff137d4b0fdcd49dca30c7cf57e578a026d2789";
    const string Ftso = "0x7bde3df0624114edb3a67dfe6753e62f4e7c1d20";
    static readonly string SolanaShop = FakeSolanaNode.Address("host-shop");
    static readonly string SolanaSpare = FakeSolanaNode.Address("host-spare");
    static readonly string SolanaPayer = FakeSolanaNode.Address("host-payer");

    [Fact]
    public async Task Invoices_settle_from_a_transfer_on_each_chain_and_survive_a_restart()
    {
        var connectionString = Environment.GetEnvironmentVariable("NEO_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(connectionString))
            Assert.Skip("Set NEO_TEST_POSTGRES to a PostgreSQL connection string to run the host test.");

        await using var neo = new FakeNeoNode();
        neo.AddToken(NeoToken, "TKN", 8);
        neo.AddToken(NeoSecondToken, "TK2", 8);
        neo.AddToken(NeoTokenWithWrongDecimals, "SHORT", 8);
        await using var neox = new FakeEvmNode(chainId: 12227332);
        // The dollar token answers for its symbol and its 6 decimals, which the plugin reads before the first invoice.
        neox.Call = (to, data) => to == NeoXDollar ? Erc20Answer(data, "XUSD", 6) : null;
        await using var bsc = new FakeEvmNode(chainId: 97);
        // BSC_USDT_CONTRACT names a contract of the operator's choosing, so its decimals are read too: 18, as the plugin counts USDT there.
        bsc.Call = (to, data) => to == Usdt ? Erc20Answer(data, "USDT", 18) : null;
        await using var near = new FakeNearNode();
        foreach (var account in NearPool)
            near.Fund(account, OneNear);
        near.Fund(NearPayer, 100 * OneNear);
        near.SetTokenBalance(FakeNearNode.Usdc, NearPayer, 1_000_000_000);
        await using var arc = new FakeEvmNode(chainId: 5042002) { AnswersLogRanges = true };
        await using var avalanche = new FakeEvmNode(chainId: 43113);
        // Flare's node also answers the oracle: the registry names the FtsoV2 contract, which quotes every feed.
        await using var flare = new FakeEvmNode(chainId: 114);
        var feeds = new Dictionary<string, BigInteger>
        {
            ["FLR"] = 500_000,          // 0.005 USD with 8 decimals
            ["XRP"] = 100_000_000,
            ["BTC"] = 6_700_000_000_000,
            ["ETH"] = 190_000_000_000,
            ["USDT"] = 100_000_000,
            ["USDC"] = 100_000_000,
        };
        flare.Call = (to, data) =>
        {
            if (to == FtsoRateProvider.ContractRegistry && data == FtsoRateProvider.ContractAddressByNameCall("FtsoV2"))
                return "0x" + new string('0', 24) + Ftso[2..];
            var feed = feeds.Keys.FirstOrDefault(symbol => data == FtsoRateProvider.GetFeedByIdCall(symbol));
            return to != Ftso || feed is null
                ? null
                : "0x" + feeds[feed].ToString("x64")[^64..] + 8.ToString("x64") + DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString("x64");
        };
        await using var iotex = new FakeEvmNode(chainId: 4690);
        await using var solana = new FakeSolanaNode();
        solana.AddWallet(SolanaShop);
        var solanaShopUsdc = solana.AddTokenAccount(SolanaShop, FakeSolanaNode.Usdc);
        solana.AddWallet(SolanaSpare);
        // The customer's wallet, as the pay page looks at it before it builds a payment: 10 SOL and 100 USDC.
        solana.AddWallet(SolanaPayer, 10_000_000_000);
        var solanaPayerUsdc = solana.AddTokenAccount(SolanaPayer, FakeSolanaNode.Usdc, amount: 100_000_000);
        var database = "neo_host_" + Guid.NewGuid().ToString("N");
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        await using (var admin = new NpgsqlConnection(builder.ConnectionString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {database}", admin);
            await create.ExecuteNonQueryAsync();
        }
        builder.Database = database;

        var root = RepositoryRoot();
        var data = Path.Combine(root, "artifacts", "host-tests", Guid.NewGuid().ToString("N"));
        var plugins = Path.Combine(data, "plugins");
        Directory.CreateDirectory(plugins);
        var config = new Dictionary<string, string?>
        {
            ["network"] = "regtest",
            ["chains"] = "none",
            ["nodefaultchain"] = "true",
            ["datadir"] = data,
            ["plugindir"] = plugins,
            ["postgres"] = builder.ConnectionString,
            ["TEST_RUNNER_ENABLED"] = "true",
            ["disable-registration"] = "false",
            ["DEBUG_PLUGINS"] = string.Join(";", typeof(NeoPlugin).Assembly.Location, typeof(BNBChainPlugin).Assembly.Location, typeof(NEARPlugin).Assembly.Location,
                typeof(ArcPlugin).Assembly.Location, typeof(AvalanchePlugin).Assembly.Location, typeof(FlarePlugin).Assembly.Location, typeof(SolanaPlugin).Assembly.Location,
                typeof(IoTeXPlugin).Assembly.Location),
            ["NEO_JSONRPC_URI"] = neo.Url,
            ["NEOX_JSONRPC_URI"] = neox.Url,
            // Two dollar tokens, one token whose decimals are set wrong, and an entry that is no token at all: the last
            // two must cost nothing but themselves.
            ["NEO_TOKENS"] = $"TKN:{NeoToken}:8:USD,TK2:{NeoSecondToken}:8:USD,SHORT:{NeoTokenWithWrongDecimals}:6,not-a-token",
            ["NEOX_TOKENS"] = $"XUSD:{NeoXDollar}:6:USD",
            ["BSC_JSONRPC_URI"] = bsc.Url,
            ["BSC_USDT_CONTRACT"] = Usdt,
            ["NEAR_JSONRPC_URI"] = near.Url,
            ["ARC_JSONRPC_URI"] = arc.Url,
            ["AVAXC_JSONRPC_URI"] = avalanche.Url,
            ["FLARE_JSONRPC_URI"] = flare.Url,
            ["IOTEX_JSONRPC_URI"] = iotex.Url,
            ["SOLANA_JSONRPC_URI"] = solana.Url,
        };
        IHost BuildHost() => Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseEnvironment("Development")
            .UseContentRoot(Path.Combine(root, "submodules", "btcpayserver", "BTCPayServer"))
            .ConfigureAppConfiguration(b => b.AddInMemoryCollection(config))
            .ConfigureLogging(b => b.ClearProviders().AddConsole().SetMinimumLevel(LogLevel.Warning))
            .ConfigureWebHostDefaults(web => web.UseKestrel().UseUrls("http://127.0.0.1:0").UseStartup<Startup>())
            .Build();

        var host = BuildHost();
        await host.StartWithTasksAsync().WaitAsync(TimeSpan.FromMinutes(3));
        // An address rests for a quarter of an hour after its invoice's last payment. This run has two addresses per
        // chain and takes many invoices through them, so the rest is switched off here and checked on its own, on IoTeX.
        var allocator = host.Services.GetRequiredService<AddressAllocator>();
        allocator.RestAfterPayment = TimeSpan.Zero;
        string invoiceId;
        string neoxInvoiceId;
        string usdtInvoiceId;
        string nearInvoiceId;
        string arcInvoiceId;
        string solanaInvoiceId;
        try
        {
            var handlers = host.Services.GetRequiredService<PaymentMethodHandlerDictionary>();
            foreach (var pmi in new[]
                     {
                         "GAS-NEO", "NEO-NEO", "TKN-NEO", "TK2-NEO", "SHORT-NEO", "GAS-NEOX", "XUSD-NEOX", "BNB-BSC", "USDT-BSC", "NEAR-NEAR", "USDC-NEAR",
                         "USDC-ARC", "EURC-ARC", "AVAX-AVAXC", "USDC-AVAXC", "FLR-FLARE", "FXRP-FLARE", "IOTX-IOTEX", "SOL-SOLANA", "USDC-SOLANA",
                     })
                Assert.True(handlers.TryGetValue(new PaymentMethodId(pmi), out _), $"{pmi} handler not registered");
            Assert.False(handlers.TryGetValue(new PaymentMethodId("BNEO-NEO"), out _), "BNEO-NEO has no testnet contract and must not be offered");
            Assert.False(handlers.TryGetValue(new PaymentMethodId("USDC-BSC"), out _), "USDC-BSC has no testnet contract and must not be offered");
            Assert.False(handlers.TryGetValue(new PaymentMethodId("USDT-NEAR"), out _), "USDT-NEAR has no testnet contract and must not be offered");
            foreach (var pmi in new[] { "USDT-AVAXC", "USDT0-FLARE", "USDT-IOTEX", "USDT-SOLANA" })
                Assert.False(handlers.TryGetValue(new PaymentMethodId(pmi), out _), $"{pmi} has no testnet contract and must not be offered");

            var address = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            var (email, password) = await CreateAdmin(host);
            var api = new BTCPayServerClient(new Uri(address), email, password);
            var store = await api.CreateStore(new CreateStoreRequest { Name = "Payment watcher host test" });

            foreach (var invalid in new[] { "not-an-address", "0x1234567890abcdef1234567890abcdef12345678" })
                await Assert.ThrowsAsync<GreenfieldValidationException>(() => api.UpdateStorePaymentMethod(store.Id, "GAS-NEO",
                    new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["addresses"] = new JArray(invalid) } }));
            await api.UpdateStorePaymentMethod(store.Id, "GAS-NEO",
                new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["addresses"] = new JArray(NeoPool) } });
            await api.UpdateStorePaymentMethod(store.Id, "GAS-NEOX",
                new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["addresses"] = new JArray(NeoXPool) } });
            // NEO and the configured tokens take the same addresses as GAS: a reservation holds across the chain's currencies.
            await api.UpdateStorePaymentMethod(store.Id, "NEO-NEO",
                new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["addresses"] = new JArray(NeoPool) } });
            await api.UpdateStorePaymentMethod(store.Id, "TKN-NEO",
                new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["addresses"] = new JArray(NeoPool) } });
            await api.UpdateStorePaymentMethod(store.Id, "TK2-NEO",
                new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["addresses"] = new JArray(NeoPool) } });
            await api.UpdateStorePaymentMethod(store.Id, "XUSD-NEOX",
                new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["addresses"] = new JArray(NeoXPool) } });
            // The setting gives SHORT 6 decimals and its contract has 8: every payment would be read a hundred times too
            // large, so the token takes no addresses.
            await Assert.ThrowsAsync<GreenfieldValidationException>(() => api.UpdateStorePaymentMethod(store.Id, "SHORT-NEO",
                new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["addresses"] = new JArray(NeoPool) } }));
            await api.UpdateStorePaymentMethod(store.Id, "BNB-BSC",
                new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["addresses"] = new JArray(BscPool) } });
            await api.UpdateStorePaymentMethod(store.Id, "USDT-BSC",
                new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["addresses"] = new JArray(BscPool) } });
            // NEAR: an account must be well formed and, if named, exist on the chain.
            foreach (var invalid in new[] { "not an account!", "ghost.testnet" })
                await Assert.ThrowsAsync<GreenfieldValidationException>(() => api.UpdateStorePaymentMethod(store.Id, "NEAR-NEAR",
                    new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["addresses"] = new JArray(invalid) } }));
            await api.UpdateStorePaymentMethod(store.Id, "NEAR-NEAR",
                new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["addresses"] = new JArray(NearPool) } });
            await api.UpdateStorePaymentMethod(store.Id, "USDC-NEAR",
                new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["addresses"] = new JArray(NearPool) } });

            await api.UpdateStorePaymentMethod(store.Id, "USDC-ARC",
                new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["addresses"] = new JArray(ArcPool) } });
            await api.UpdateStorePaymentMethod(store.Id, "USDC-AVAXC",
                new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["addresses"] = new JArray(AvalanchePool) } });
            await api.UpdateStorePaymentMethod(store.Id, "FLR-FLARE",
                new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["addresses"] = new JArray(FlarePool) } });
            await api.UpdateStorePaymentMethod(store.Id, "IOTX-IOTEX",
                new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["addresses"] = new JArray(IoTeXPool) } });
            // Solana: a receiving address is a wallet, not one of its token accounts, and for a token its token account must exist.
            foreach (var invalid in new[] { "0x1234567890abcdef1234567890abcdef12345678", solanaShopUsdc, SolanaSpare })
                await Assert.ThrowsAsync<GreenfieldValidationException>(() => api.UpdateStorePaymentMethod(store.Id, "USDC-SOLANA",
                    new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["addresses"] = new JArray(invalid) } }));
            await api.UpdateStorePaymentMethod(store.Id, "SOL-SOLANA",
                new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["addresses"] = new JArray(SolanaShop) } });
            await api.UpdateStorePaymentMethod(store.Id, "USDC-SOLANA",
                new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["addresses"] = new JArray(SolanaShop) } });

            host.Services.GetRequiredService<ChainActivationService<ArcPlugin>>().Invalidate();
            host.Services.GetRequiredService<ChainActivationService<AvalanchePlugin>>().Invalidate();
            host.Services.GetRequiredService<ChainActivationService<FlarePlugin>>().Invalidate();
            host.Services.GetRequiredService<ChainActivationService<IoTeXPlugin>>().Invalidate();
            host.Services.GetRequiredService<ChainActivationService<SolanaPlugin>>().Invalidate();
            host.Services.GetRequiredService<ChainActivationService<NeoPlugin>>().Invalidate();
            host.Services.GetRequiredService<ChainActivationService<BNBChainPlugin>>().Invalidate();
            host.Services.GetRequiredService<ChainActivationService<NEARPlugin>>().Invalidate();
            var neoRpc = host.Services.GetRequiredService<ChainRpcProvider<NeoPlugin>>();
            var bnbRpc = host.Services.GetRequiredService<ChainRpcProvider<BNBChainPlugin>>();
            var nearRpc = host.Services.GetRequiredService<ChainRpcProvider<NEARPlugin>>();
            var states = host.Services.GetRequiredService<ChainStateStore>();
            foreach (var chainId in new[] { "NEO", "NEOX" })
                await Eventually(async () =>
                {
                    await neoRpc.UpdateSummary(chainId, CancellationToken.None);
                    return neoRpc.IsAvailable(chainId);
                }, $"{chainId} never became available");
            await Eventually(async () =>
            {
                await bnbRpc.UpdateSummary("BSC", CancellationToken.None);
                return bnbRpc.IsAvailable("BSC");
            }, "BSC never became available");
            await Eventually(async () =>
            {
                await nearRpc.UpdateSummary("NEAR", CancellationToken.None);
                return nearRpc.IsAvailable("NEAR");
            }, "NEAR never became available");
            var arcRpc = host.Services.GetRequiredService<ChainRpcProvider<ArcPlugin>>();
            var avalancheRpc = host.Services.GetRequiredService<ChainRpcProvider<AvalanchePlugin>>();
            var flareRpc = host.Services.GetRequiredService<ChainRpcProvider<FlarePlugin>>();
            var iotexRpc = host.Services.GetRequiredService<ChainRpcProvider<IoTeXPlugin>>();
            var solanaRpc = host.Services.GetRequiredService<ChainRpcProvider<SolanaPlugin>>();
            await Eventually(async () =>
            {
                await arcRpc.UpdateSummary("ARC", CancellationToken.None);
                return arcRpc.IsAvailable("ARC");
            }, "Arc never became available");
            await Eventually(async () =>
            {
                await avalancheRpc.UpdateSummary("AVAXC", CancellationToken.None);
                return avalancheRpc.IsAvailable("AVAXC");
            }, "Avalanche never became available");
            await Eventually(async () =>
            {
                await flareRpc.UpdateSummary("FLARE", CancellationToken.None);
                return flareRpc.IsAvailable("FLARE");
            }, "Flare never became available");
            await Eventually(async () =>
            {
                await iotexRpc.UpdateSummary("IOTEX", CancellationToken.None);
                return iotexRpc.IsAvailable("IOTEX");
            }, "IoTeX never became available");
            await Eventually(async () =>
            {
                await solanaRpc.UpdateSummary("SOLANA", CancellationToken.None);
                return solanaRpc.IsAvailable("SOLANA");
            }, "Solana never became available");

            // Neo N3: two invoices take two different addresses, a transfer settles the first.
            var invoice = await CreateInvoice(api, store.Id, "GAS-NEO", "GAS", 1.5m);
            var second = await CreateInvoice(api, store.Id, "GAS-NEO", "GAS", 1.5m);
            var prompt = Assert.Single(await api.GetInvoicePaymentMethods(invoice.Id));
            var secondPrompt = Assert.Single(await api.GetInvoicePaymentMethods(second.Id));
            Assert.Contains(prompt.Destination, NeoPool);
            Assert.Contains(secondPrompt.Destination, NeoPool);
            Assert.NotEqual(prompt.Destination, secondPrompt.Destination);
            Assert.StartsWith($"neo:{prompt.Destination}?asset=gas&amount=1.5", prompt.PaymentLink);
            await Assert.ThrowsAsync<GreenfieldAPIException>(() => CreateInvoice(api, store.Id, "GAS-NEO", "GAS", 1.5m));   // the pool is exhausted
            // ... for every currency of the chain: an address serves one open invoice at a time, whatever the invoice is
            // paid in, so a transfer in the wrong currency can never land on somebody else's invoice.
            await Assert.ThrowsAsync<GreenfieldAPIException>(() => CreateInvoice(api, store.Id, "NEO-NEO", "NEO", 3m));

            var checkout = await http.GetAsync(invoice.CheckoutLink);
            checkout.EnsureSuccessStatusCode();
            Assert.Contains("GAS", await checkout.Content.ReadAsStringAsync());

            neo.AddBlock(out var neoTx, Payer, prompt.Destination, 150_000_000);
            await Eventually(async () => (await api.GetInvoice(invoice.Id)).Status == InvoiceStatus.Settled, "the Neo N3 invoice did not settle");
            var paid = Assert.Single(await api.GetInvoicePaymentMethods(invoice.Id));
            var payment = Assert.Single(paid.Payments);
            Assert.Equal(1.5m, payment.Value);
            Assert.Equal(InvoicePaymentMethodDataModel.Payment.PaymentStatus.Settled, payment.Status);
            Assert.StartsWith(neoTx!, payment.Id);
            Assert.Equal(InvoiceStatus.New, (await api.GetInvoice(second.Id)).Status);
            invoiceId = invoice.Id;

            // NEO cannot be divided: the invoice asks for whole NEO, the link says so, and the transfer is the integer 3.
            var wholeInvoice = await CreateInvoice(api, store.Id, "NEO-NEO", "NEO", 3m);
            var wholePrompt = Assert.Single(await api.GetInvoicePaymentMethods(wholeInvoice.Id));
            // It takes the address the settled GAS invoice gave back; the other one is still held by the open GAS invoice.
            Assert.Equal(prompt.Destination, wholePrompt.Destination);
            Assert.Equal(3m, wholePrompt.Due);
            Assert.Equal($"neo:{wholePrompt.Destination}?asset=neo&amount=3", wholePrompt.PaymentLink);
            neo.AddBlock(out var wholeTx, Payer, wholePrompt.Destination, 3, contract: TokenRegistry.NeoHash);
            await Eventually(async () => (await api.GetInvoice(wholeInvoice.Id)).Status == InvoiceStatus.Settled, "the NEO invoice did not settle");
            var wholePayment = Assert.Single((await api.GetInvoicePaymentMethods(wholeInvoice.Id)).Single().Payments);
            Assert.Equal(3m, wholePayment.Value);
            Assert.StartsWith(wholeTx!, wholePayment.Id);

            // A NEP-17 token from NEO_TOKENS: the link names it by its script hash without "0x", as NEP-9 has it.
            var tokenInvoice = await CreateInvoice(api, store.Id, "TKN-NEO", "TKN", 12.5m);
            var tokenPrompt = Assert.Single(await api.GetInvoicePaymentMethods(tokenInvoice.Id));
            Assert.Contains(tokenPrompt.Destination, NeoPool);
            Assert.Equal($"neo:{tokenPrompt.Destination}?asset={NeoToken[2..]}&amount=12.5", tokenPrompt.PaymentLink);
            neo.AddBlock(out var tokenTx, Payer, tokenPrompt.Destination, 1_250_000_000, contract: NeoToken);
            await Eventually(async () => (await api.GetInvoice(tokenInvoice.Id)).Status == InvoiceStatus.Settled, "the NEP-17 token invoice did not settle");
            var tokenPayment = Assert.Single((await api.GetInvoicePaymentMethods(tokenInvoice.Id)).Single().Payments);
            Assert.Equal(12.5m, tokenPayment.Value);
            Assert.StartsWith(tokenTx!, tokenPayment.Id);

            // One invoice in two currencies of the chain: both are dollar tokens, so an invoice in dollars asks for the
            // same amount of either, at one address for both, and is settled by a payment in the second.
            var twoWays = await api.CreateInvoice(store.Id, new CreateInvoiceRequest
            {
                Currency = "USD",
                Amount = 5m,
                Checkout = new InvoiceDataBase.CheckoutOptions
                {
                    PaymentMethods = ["TKN-NEO", "TK2-NEO"],
                    LazyPaymentMethods = false,
                    SpeedPolicy = SpeedPolicy.HighSpeed,
                    Expiration = TimeSpan.FromHours(1),
                },
            });
            var twoPrompts = await api.GetInvoicePaymentMethods(twoWays.Id);
            Assert.Equal(["TK2-NEO", "TKN-NEO"], twoPrompts.Select(p => p.PaymentMethodId).Order());
            Assert.All(twoPrompts, p => Assert.Equal(5m, p.Due));
            var sharedAddress = Assert.Single(twoPrompts.Select(p => p.Destination).Distinct());
            Assert.Equal(prompt.Destination, sharedAddress);
            neo.AddBlock(out var twoWaysTx, Payer, sharedAddress, 500_000_000, contract: NeoSecondToken);
            await Eventually(async () => (await api.GetInvoice(twoWays.Id)).Status == InvoiceStatus.Settled, "the invoice in two currencies did not settle");
            var paidIn = Assert.Single(await api.GetInvoicePaymentMethods(twoWays.Id), p => p.Payments.Count > 0);
            Assert.Equal("TK2-NEO", paidIn.PaymentMethodId);
            Assert.StartsWith(twoWaysTx!, Assert.Single(paidIn.Payments).Id);

            // Neo X: a native transfer of exactly the due amount, read from the block and its receipt.
            var neoxInvoice = await CreateInvoice(api, store.Id, "GAS-NEOX", "GAS", 1.5m);
            var neoxPrompt = Assert.Single(await api.GetInvoicePaymentMethods(neoxInvoice.Id));
            Assert.Contains(neoxPrompt.Destination, NeoXPool.Select(a => a.ToLowerInvariant()));
            Assert.Equal($"ethereum:{neoxPrompt.Destination}@12227332?value=1500000000000000000", neoxPrompt.PaymentLink);
            neox.AddBlock(out var neoxTx, EvmPayer, neoxPrompt.Destination, BigInteger.Parse("1500000000000000000"));
            await Eventually(async () => (await api.GetInvoice(neoxInvoice.Id)).Status == InvoiceStatus.Settled, "the Neo X invoice did not settle");
            var neoxPayment = Assert.Single((await api.GetInvoicePaymentMethods(neoxInvoice.Id)).Single().Payments);
            Assert.Equal(1.5m, neoxPayment.Value);
            Assert.StartsWith(neoxTx!, neoxPayment.Id);
            neoxInvoiceId = neoxInvoice.Id;

            // ... and an ERC-20 token from NEOX_TOKENS, with 6 decimals: a Transfer log of its contract.
            var dollarInvoice = await CreateInvoice(api, store.Id, "XUSD-NEOX", "XUSD", 25m);
            var dollarPrompt = Assert.Single(await api.GetInvoicePaymentMethods(dollarInvoice.Id));
            Assert.Contains(dollarPrompt.Destination, NeoXPool.Select(a => a.ToLowerInvariant()));
            Assert.Equal($"ethereum:{NeoXDollar}@12227332/transfer?address={dollarPrompt.Destination}&uint256=25000000", dollarPrompt.PaymentLink);
            neox.AddTokenTransfer(out var dollarTx, NeoXDollar, EvmPayer, dollarPrompt.Destination, 25_000_000);
            await Eventually(async () => (await api.GetInvoice(dollarInvoice.Id)).Status == InvoiceStatus.Settled, "the Neo X token invoice did not settle");
            var dollarPayment = Assert.Single((await api.GetInvoicePaymentMethods(dollarInvoice.Id)).Single().Payments);
            Assert.Equal(25m, dollarPayment.Value);
            Assert.StartsWith(dollarTx, dollarPayment.Id);

            // BNB Smart Chain: a BEP-20 transfer is a Transfer log of the token contract, recorded once six more blocks exist.
            var usdtInvoice = await CreateInvoice(api, store.Id, "USDT-BSC", "USDT", 10m);
            var usdtPrompt = Assert.Single(await api.GetInvoicePaymentMethods(usdtInvoice.Id));
            Assert.Contains(usdtPrompt.Destination, BscPool);
            Assert.Equal($"ethereum:{Usdt}@97/transfer?address={usdtPrompt.Destination}&uint256=10000000000000000000", usdtPrompt.PaymentLink);
            bsc.AddTokenTransfer(out var usdtTx, Usdt, EvmPayer, usdtPrompt.Destination, BigInteger.Parse("10000000000000000000"));
            Assert.Equal(InvoiceStatus.New, (await api.GetInvoice(usdtInvoice.Id)).Status);   // not final yet
            bsc.AddBlocks(6);
            await Eventually(async () => (await api.GetInvoice(usdtInvoice.Id)).Status == InvoiceStatus.Settled, "the USDT invoice did not settle");
            var usdtPayment = Assert.Single((await api.GetInvoicePaymentMethods(usdtInvoice.Id)).Single().Payments);
            Assert.Equal(10m, usdtPayment.Value);
            Assert.StartsWith(usdtTx, usdtPayment.Id);
            usdtInvoiceId = usdtInvoice.Id;

            // ... and the chain's own coin, from the block's transactions and the receipt.
            var bnbInvoice = await CreateInvoice(api, store.Id, "BNB-BSC", "BNB", 0.5m);
            var bnbPrompt = Assert.Single(await api.GetInvoicePaymentMethods(bnbInvoice.Id));
            Assert.Contains(bnbPrompt.Destination, BscPool);
            Assert.Equal($"ethereum:{bnbPrompt.Destination}@97?value=500000000000000000", bnbPrompt.PaymentLink);
            bsc.AddBlock(out var bnbTx, EvmPayer, bnbPrompt.Destination, BigInteger.Parse("500000000000000000"));
            bsc.AddBlocks(6);
            await Eventually(async () => (await api.GetInvoice(bnbInvoice.Id)).Status == InvoiceStatus.Settled, "the BNB invoice did not settle");
            var bnbPayment = Assert.Single((await api.GetInvoicePaymentMethods(bnbInvoice.Id)).Single().Payments);
            Assert.Equal(0.5m, bnbPayment.Value);
            Assert.StartsWith(bnbTx!, bnbPayment.Id);

            // NEAR: the checkout links to the pay page; the payment is found from the account's balance and named by its transaction.
            var nearInvoice = await CreateInvoice(api, store.Id, "NEAR-NEAR", "NEAR", 1.5m);
            var nearPrompt = Assert.Single(await api.GetInvoicePaymentMethods(nearInvoice.Id));
            Assert.Contains(nearPrompt.Destination, NearPool);
            Assert.Contains($"/plugins/near/pay/{nearInvoice.Id}/NEAR-NEAR", nearPrompt.PaymentLink);
            var payPage = await http.GetAsync(nearPrompt.PaymentLink);
            payPage.EnsureSuccessStatusCode();
            var payHtml = await payPage.Content.ReadAsStringAsync();
            Assert.Contains(nearPrompt.Destination, payHtml);
            Assert.Contains("1.5", payHtml);
            var nearCheckout = await http.GetAsync(nearInvoice.CheckoutLink);
            nearCheckout.EnsureSuccessStatusCode();
            Assert.Contains("/plugins/near/pay/", await nearCheckout.Content.ReadAsStringAsync());
            near.AddNativeTransfer(out var nearTx, NearPayer, nearPrompt.Destination, 3 * OneNear / 2, crossShard: true);
            near.AddBlocks(2);
            await Eventually(async () => (await api.GetInvoice(nearInvoice.Id)).Status == InvoiceStatus.Settled, "the NEAR invoice did not settle");
            var nearPayment = Assert.Single((await api.GetInvoicePaymentMethods(nearInvoice.Id)).Single().Payments);
            Assert.Equal(1.5m, nearPayment.Value);
            Assert.StartsWith(nearTx, nearPayment.Id);
            nearInvoiceId = nearInvoice.Id;

            // ... and USDC on NEAR, a NEP-141 transfer call naming the account, with the invoice id as memo.
            var usdcInvoice = await CreateInvoice(api, store.Id, "USDC-NEAR", "USDC", 10m);
            var usdcPrompt = Assert.Single(await api.GetInvoicePaymentMethods(usdcInvoice.Id));
            Assert.Contains(usdcPrompt.Destination, NearPool);
            near.AddTokenTransfer(out var usdcTx, FakeNearNode.Usdc, NearPayer, usdcPrompt.Destination, 10_000_000, memo: usdcInvoice.Id);
            near.AddBlocks(2);
            await Eventually(async () => (await api.GetInvoice(usdcInvoice.Id)).Status == InvoiceStatus.Settled, "the USDC on NEAR invoice did not settle");
            var usdcPayment = Assert.Single((await api.GetInvoicePaymentMethods(usdcInvoice.Id)).Single().Payments);
            Assert.Equal(10m, usdcPayment.Value);
            Assert.StartsWith(usdcTx, usdcPayment.Id);

            // Arc: USDC is the chain's coin. A smart account pays, so the transaction itself carries no value and makes no
            // ERC-20 call: the payment exists only as the coin's transfer log, which is what the listener reads, a span at a time.
            var arcInvoice = await CreateInvoice(api, store.Id, "USDC-ARC", "USDC", 12.5m);
            var arcPrompt = Assert.Single(await api.GetInvoicePaymentMethods(arcInvoice.Id));
            Assert.Contains(arcPrompt.Destination, ArcPool);
            Assert.Equal($"ethereum:{arcPrompt.Destination}@5042002?value=12500000000000000000", arcPrompt.PaymentLink);
            arc.AddLogs(out var arcTx, EvmPayer, EntryPoint, BigInteger.Zero,
                (ArcChains.UsdcTransferLog, EvmPayer, arcPrompt.Destination, BigInteger.Parse("12500000000000000000")));
            arc.AddBlocks(2);
            await Eventually(async () => (await api.GetInvoice(arcInvoice.Id)).Status == InvoiceStatus.Settled, "the Arc invoice did not settle");
            var arcPayment = Assert.Single((await api.GetInvoicePaymentMethods(arcInvoice.Id)).Single().Payments);
            Assert.Equal(12.5m, arcPayment.Value);
            Assert.StartsWith(arcTx, arcPayment.Id);
            arcInvoiceId = arcInvoice.Id;

            // A transfer that was on the chain before an invoice took its address is not that invoice's payment,
            // whatever the clocks say. Each address of the pool receives one here, so the next invoice takes an
            // address that has one, and the chain's clock runs ten minutes ahead of the server's, which puts the
            // transfers' time after the invoice's: told by the two clocks they would pay it. Arc's client reads the
            // newest blocks of each turn again in the turns that follow, so the recorder is handed these transfers
            // once more after the address has changed hands, and must turn them away by their block.
            arc.ClockOffset = TimeSpan.FromMinutes(10);
            foreach (var free in ArcPool)
                arc.AddLogs(out _, EvmPayer, EntryPoint, BigInteger.Zero, (ArcChains.UsdcTransferLog, EvmPayer, free, BigInteger.Parse("7000000000000000000")));
            arc.ClockOffset = TimeSpan.Zero;
            var earlier = arc.Tip;
            arc.AddBlocks(2);
            // The server has seen their blocks before the invoice asks for an address.
            await Eventually(async () => (await states.Get("Chains.ARC.Listener"))?.LastBlockIndex >= earlier, "the Arc listener did not pass the transfers nobody was waiting for");
            var arcLater = await CreateInvoice(api, store.Id, "USDC-ARC", "USDC", 7m);
            var arcLaterPrompt = Assert.Single(await api.GetInvoicePaymentMethods(arcLater.Id));
            Assert.Contains(arcLaterPrompt.Destination, ArcPool);
            // The listener reads on with the address watched: the turn that takes it past these new blocks has read the earlier ones again.
            arc.AddBlocks(3);
            var readOn = arc.Tip - 1;
            await Eventually(async () => (await states.Get("Chains.ARC.Listener"))?.LastBlockIndex >= readOn, "the Arc listener did not read on");
            Assert.Equal(InvoiceStatus.New, (await api.GetInvoice(arcLater.Id)).Status);
            Assert.Empty(Assert.Single(await api.GetInvoicePaymentMethods(arcLater.Id)).Payments);
            // Its own payment, in a block made after it took the address, settles it.
            arc.AddLogs(out var arcLaterTx, EvmPayer, EntryPoint, BigInteger.Zero,
                (ArcChains.UsdcTransferLog, EvmPayer, arcLaterPrompt.Destination, BigInteger.Parse("7000000000000000000")));
            arc.AddBlocks(2);
            await Eventually(async () => (await api.GetInvoice(arcLater.Id)).Status == InvoiceStatus.Settled, "the later Arc invoice did not settle");
            var arcLaterPayment = Assert.Single((await api.GetInvoicePaymentMethods(arcLater.Id)).Single().Payments);
            Assert.Equal(7m, arcLaterPayment.Value);
            Assert.StartsWith(arcLaterTx, arcLaterPayment.Id);

            // Avalanche: Circle's USDC, a token with 6 decimals, final two blocks later. The server's clock runs three
            // minutes ahead of the chain's here: the payment's block carries a time three minutes before the invoice's.
            // It is the invoice's payment all the same: it is in a block made after the invoice took its address,
            // and the two clocks have five minutes of allowance.
            var avalancheInvoice = await CreateInvoice(api, store.Id, "USDC-AVAXC", "USDC", 10m);
            var avalanchePrompt = Assert.Single(await api.GetInvoicePaymentMethods(avalancheInvoice.Id));
            Assert.Contains(avalanchePrompt.Destination, AvalanchePool);
            Assert.Equal($"ethereum:{AvalancheChains.FujiUsdc}@43113/transfer?address={avalanchePrompt.Destination}&uint256=10000000", avalanchePrompt.PaymentLink);
            avalanche.ClockOffset = TimeSpan.FromMinutes(-3);
            avalanche.AddTokenTransfer(out var avalancheTx, AvalancheChains.FujiUsdc, EvmPayer, avalanchePrompt.Destination, 10_000_000);
            avalanche.AddBlocks(2);
            avalanche.ClockOffset = TimeSpan.Zero;
            await Eventually(async () => (await api.GetInvoice(avalancheInvoice.Id)).Status == InvoiceStatus.Settled, "the Avalanche invoice did not settle");
            var avalanchePayment = Assert.Single((await api.GetInvoicePaymentMethods(avalancheInvoice.Id)).Single().Payments);
            Assert.Equal(10m, avalanchePayment.Value);
            Assert.StartsWith(avalancheTx, avalanchePayment.Id);

            // Flare: an invoice in dollars, paid in FLR at the price Flare's own oracle gives: 10 USD at 0.005 USD is 2000 FLR.
            var flareInvoice = await CreateInvoice(api, store.Id, "FLR-FLARE", "USD", 10m);
            var flarePrompt = Assert.Single(await api.GetInvoicePaymentMethods(flareInvoice.Id));
            Assert.Contains(flarePrompt.Destination, FlarePool);
            Assert.Equal(0.005m, flarePrompt.Rate);
            Assert.Equal(2000m, flarePrompt.Due);
            Assert.Equal($"ethereum:{flarePrompt.Destination}@114?value=2000000000000000000000", flarePrompt.PaymentLink);
            flare.AddBlock(out var flareTx, EvmPayer, flarePrompt.Destination, BigInteger.Parse("2000000000000000000000"));
            flare.AddBlocks(2);
            await Eventually(async () => (await api.GetInvoice(flareInvoice.Id)).Status == InvoiceStatus.Settled, "the Flare invoice did not settle");
            var flarePayment = Assert.Single((await api.GetInvoicePaymentMethods(flareInvoice.Id)).Single().Payments);
            Assert.Equal(2000m, flarePayment.Value);
            Assert.StartsWith(flareTx!, flarePayment.Id);

            // IoTeX: the chain's coin, a plain transfer as IoTeX's own wallets send it, read from the block and its receipt,
            // final two blocks later.
            var iotexInvoice = await CreateInvoice(api, store.Id, "IOTX-IOTEX", "IOTX", 250m);
            var iotexPrompt = Assert.Single(await api.GetInvoicePaymentMethods(iotexInvoice.Id));
            Assert.Contains(iotexPrompt.Destination, IoTeXPool);
            Assert.Equal($"ethereum:{iotexPrompt.Destination}@4690?value=250000000000000000000", iotexPrompt.PaymentLink);
            // A transfer in a block the server has not seen before, made ten minutes before the invoice by the
            // block's time: what a node hands over that had stopped following its chain and catches up. Its block
            // is new to the server, so the block alone does not tell it from the payment; its time does.
            iotex.ClockOffset = TimeSpan.FromMinutes(-10);
            var catchingUp = iotex.AddBlock(out _, EvmPayer, iotexPrompt.Destination, BigInteger.Parse("250000000000000000000"));
            iotex.ClockOffset = TimeSpan.Zero;
            iotex.AddBlocks(2);
            await Eventually(async () => (await states.Get("Chains.IOTEX.Listener"))?.LastBlockIndex >= catchingUp, "the IoTeX listener did not read the older transfer's block");
            Assert.Equal(InvoiceStatus.New, (await api.GetInvoice(iotexInvoice.Id)).Status);
            Assert.Empty(Assert.Single(await api.GetInvoicePaymentMethods(iotexInvoice.Id)).Payments);
            iotex.AddBlock(out var iotexTx, EvmPayer, iotexPrompt.Destination, BigInteger.Parse("250000000000000000000"));
            Assert.Equal(InvoiceStatus.New, (await api.GetInvoice(iotexInvoice.Id)).Status);   // not final yet
            iotex.AddBlocks(2);
            await Eventually(async () => (await api.GetInvoice(iotexInvoice.Id)).Status == InvoiceStatus.Settled, "the IoTeX invoice did not settle");
            var iotexPayment = Assert.Single((await api.GetInvoicePaymentMethods(iotexInvoice.Id)).Single().Payments);
            Assert.Equal(250m, iotexPayment.Value);
            Assert.StartsWith(iotexTx!, iotexPayment.Id);

            // An address rests after its invoice's last payment: until then no other invoice takes it, so a second
            // transfer the same customer sends by mistake cannot become somebody else's payment. With the rest on,
            // the next invoice gets the pool's other address, and a third finds none: one rests, one is held.
            allocator.RestAfterPayment = TimeSpan.FromHours(1);
            var iotexNext = await CreateInvoice(api, store.Id, "IOTX-IOTEX", "IOTX", 250m);
            var iotexNextPrompt = Assert.Single(await api.GetInvoicePaymentMethods(iotexNext.Id));
            Assert.Contains(iotexNextPrompt.Destination, IoTeXPool);
            Assert.NotEqual(iotexPrompt.Destination, iotexNextPrompt.Destination);
            await Assert.ThrowsAsync<GreenfieldAPIException>(() => CreateInvoice(api, store.Id, "IOTX-IOTEX", "IOTX", 250m));
            // Without the rest the paid address is free at once, as in the remainder of this run.
            allocator.RestAfterPayment = TimeSpan.Zero;
            var iotexThird = await CreateInvoice(api, store.Id, "IOTX-IOTEX", "IOTX", 250m);
            Assert.Equal(iotexPrompt.Destination, Assert.Single(await api.GetInvoicePaymentMethods(iotexThird.Id)).Destination);

            // Solana: two open invoices share the store's one address; each carries its own Solana Pay reference.
            var solInvoice = await CreateInvoice(api, store.Id, "SOL-SOLANA", "SOL", 1.5m);
            var solSecond = await CreateInvoice(api, store.Id, "SOL-SOLANA", "SOL", 1.5m);
            var solPrompt = Assert.Single(await api.GetInvoicePaymentMethods(solInvoice.Id));
            var solSecondPrompt = Assert.Single(await api.GetInvoicePaymentMethods(solSecond.Id));
            Assert.Equal(SolanaShop, solPrompt.Destination);
            Assert.Equal(SolanaShop, solSecondPrompt.Destination);
            var solReference = Reference(solPrompt.PaymentLink, $"solana:{SolanaShop}?amount=1.5");
            var solSecondReference = Reference(solSecondPrompt.PaymentLink, $"solana:{SolanaShop}?amount=1.5");
            Assert.NotEqual(solReference, solSecondReference);
            var solCheckout = await http.GetAsync(solInvoice.CheckoutLink);
            solCheckout.EnsureSuccessStatusCode();
            Assert.Contains("SOL", await solCheckout.Content.ReadAsStringAsync());

            // The checkout keeps the Solana Pay link in its QR code, for a wallet app to scan, and its button opens the
            // plugin's pay page, for a wallet in the browser, which cannot scan.
            var solPagePath = $"/plugins/solana/pay/{solInvoice.Id}/SOL-SOLANA";
            var solModel = JObject.Parse(await http.GetStringAsync($"/i/{solInvoice.Id}/status?paymentMethodId=SOL-SOLANA"));
            Assert.Equal(solPrompt.PaymentLink, solModel["invoiceBitcoinUrlQR"]!.Value<string>());
            Assert.EndsWith(solPagePath, solModel["invoiceBitcoinUrl"]!.Value<string>());
            Assert.True(solModel["showPayInWalletButton"]!.Value<bool>());
            var solPage = await http.GetAsync(solPagePath);
            solPage.EnsureSuccessStatusCode();
            var solPageHtml = await solPage.Content.ReadAsStringAsync();
            Assert.Contains(SolanaShop, solPageHtml);
            Assert.Contains(solReference, solPageHtml);
            Assert.Contains("Pay 1.5 SOL", solPageHtml);
            Assert.Contains("data-chain=\"solana:devnet\"", solPageHtml);
            Assert.Contains($"data-transaction-url=\"{solPagePath}/transaction\"", solPageHtml);
            // The page's script is served from the plugin's assembly, at the address the page names.
            var scriptAddress = System.Text.RegularExpressions.Regex.Match(solPageHtml, "<script[^>]*\\ssrc=\"(/Resources/solanapay/app\\.js[^\"]*)\"").Groups[1].Value;
            Assert.StartsWith("/Resources/solanapay/app.js", scriptAddress);
            Assert.Contains("wallet-standard:app-ready", await http.GetStringAsync(System.Net.WebUtility.HtmlDecode(scriptAddress)));

            // The page's script posts the account of the wallet that connected and gets the invoice's transfer for it:
            // unsigned, from that account to the store's wallet, the amount due, the invoice's reference in it.
            async Task<(System.Net.HttpStatusCode Status, JObject Body)> Prepare(string invoiceId, string method, string? account)
            {
                var answer = await http.PostAsync($"/plugins/solana/pay/{invoiceId}/{method}/transaction",
                    new StringContent(new JObject { ["account"] = account }.ToString(), System.Text.Encoding.UTF8, "application/json"));
                var text = await answer.Content.ReadAsStringAsync();
                return (answer.StatusCode, text.TrimStart().StartsWith('{') ? JObject.Parse(text) : new JObject());
            }
            var refused = await Prepare(solInvoice.Id, "SOL-SOLANA", "not-an-account");
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, refused.Status);
            Assert.Contains("did not name a Solana account", refused.Body["message"]!.Value<string>());
            // An account far too long for 32 bytes of Base58 is refused on its length, and a body far too long for
            // an account never reaches the action at all. Decoding either would cost time squared in the length.
            var longAccount = await Prepare(solInvoice.Id, "SOL-SOLANA", new string('z', 900));
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, longAccount.Status);
            var hugeBody = await http.PostAsync($"/plugins/solana/pay/{solInvoice.Id}/SOL-SOLANA/transaction",
                new StringContent(new JObject { ["account"] = new string('z', 200_000) }.ToString(), System.Text.Encoding.UTF8, "application/json"));
            Assert.Equal(System.Net.HttpStatusCode.RequestEntityTooLarge, hugeBody.StatusCode);
            var prepared = await Prepare(solInvoice.Id, "SOL-SOLANA", SolanaPayer);
            Assert.Equal(System.Net.HttpStatusCode.OK, prepared.Status);
            var solWire = SolanaWire.Parse(Convert.FromBase64String(prepared.Body["transaction"]!.Value<string>()!));
            Assert.Equal(new byte[64], Assert.Single(solWire.Signatures));
            Assert.Equal(solana.Blockhash, solWire.Blockhash);
            var solTransfer = Assert.Single(solWire.Instructions);
            Assert.Equal(SolanaAddress.SystemProgram, solTransfer.Program);
            Assert.Equal([SolanaPayer, SolanaShop, solReference], solTransfer.Accounts);
            Assert.Equal(1_500_000_000ul, SolanaWire.SystemTransferLamports(solTransfer.Data));
            // A wallet that cannot pay is told why, in words; nothing is built.
            var empty = await Prepare(solSecond.Id, "SOL-SOLANA", FakeSolanaNode.Address("host-empty-wallet"));
            Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, empty.Status);
            Assert.Equal("This wallet holds no SOL on Solana devnet.", empty.Body["message"]!.Value<string>());
            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Prepare("no-such-invoice", "SOL-SOLANA", SolanaPayer)).Status);

            // A transfer typed by hand names no invoice and settles none; the wallet's transfer with the second reference settles the
            // second. It comes in the transaction format wallets also send since September 2026, version 1.
            solana.AddSolTransfer(out _, SolanaPayer, SolanaShop, 1_500_000_000);
            solana.AddSolTransfer(out var solTx, SolanaPayer, SolanaShop, 1_500_000_000, [solSecondReference], version: 1);
            solana.AddSlots(10);
            await Eventually(async () => (await api.GetInvoice(solSecond.Id)).Status == InvoiceStatus.Settled, "the second Solana invoice did not settle");
            var solPayment = Assert.Single((await api.GetInvoicePaymentMethods(solSecond.Id)).Single().Payments);
            Assert.Equal(1.5m, solPayment.Value);
            Assert.StartsWith(solTx, solPayment.Id);
            Assert.Equal(InvoiceStatus.New, (await api.GetInvoice(solInvoice.Id)).Status);
            solanaInvoiceId = solSecond.Id;
            // A paid invoice takes no further payment from the page.
            var late = await Prepare(solSecond.Id, "SOL-SOLANA", SolanaPayer);
            Assert.Equal(System.Net.HttpStatusCode.Conflict, late.Status);
            Assert.Equal("This invoice is paid already.", late.Body["message"]!.Value<string>());
            // ... and its pay page leads back to the checkout, which shows it as paid.
            var paidPage = await http.GetAsync($"/plugins/solana/pay/{solSecond.Id}/SOL-SOLANA");
            paidPage.EnsureSuccessStatusCode();
            Assert.StartsWith($"/i/{solSecond.Id}", paidPage.RequestMessage!.RequestUri!.AbsolutePath);

            // USDC on Solana arrives at the wallet's token account; the wallet itself is not named by the transaction.
            var solUsdcInvoice = await CreateInvoice(api, store.Id, "USDC-SOLANA", "USDC", 10m);
            var solUsdcPrompt = Assert.Single(await api.GetInvoicePaymentMethods(solUsdcInvoice.Id));
            Assert.Equal(SolanaShop, solUsdcPrompt.Destination);
            var solUsdcReference = Reference(solUsdcPrompt.PaymentLink, $"solana:{SolanaShop}?amount=10");
            Assert.Contains($"&spl-token={FakeSolanaNode.Usdc}&reference=", solUsdcPrompt.PaymentLink);
            // From the pay page a token is paid with a checked transfer between the two wallets' token accounts.
            var preparedUsdc = await Prepare(solUsdcInvoice.Id, "USDC-SOLANA", SolanaPayer);
            Assert.Equal(System.Net.HttpStatusCode.OK, preparedUsdc.Status);
            var usdcTransfer = Assert.Single(SolanaWire.Parse(Convert.FromBase64String(preparedUsdc.Body["transaction"]!.Value<string>()!)).Instructions);
            Assert.Equal(SolanaAddress.TokenProgram, usdcTransfer.Program);
            Assert.Equal([solanaPayerUsdc, FakeSolanaNode.Usdc, solanaShopUsdc, SolanaPayer, solUsdcReference], usdcTransfer.Accounts);
            Assert.Equal((10_000_000ul, (byte)6), SolanaWire.TransferChecked(usdcTransfer.Data));
            // The node now keeps its newest slots out of the finalized view, which is the view the listener reads:
            // the payment below is on the chain, and the listener cannot see it yet. The page must prepare no second
            // one, and must be able to say what became of the first.
            solana.FinalizedLag = 40;
            solana.AddTokenTransfer(out var solUsdcTx, FakeSolanaNode.Usdc, SolanaPayer, SolanaShop, 10_000_000, [solUsdcReference]);
            var pending = await Prepare(solUsdcInvoice.Id, "USDC-SOLANA", SolanaPayer);
            Assert.Equal(System.Net.HttpStatusCode.Conflict, pending.Status);
            Assert.Equal(solUsdcTx, pending.Body["signature"]!.Value<string>());
            var sent = await http.GetStringAsync($"/plugins/solana/pay/{solUsdcInvoice.Id}/USDC-SOLANA/sent?signature={solUsdcTx}&lastValidBlockHeight={solana.Slot + 150}");
            Assert.Equal("paid", JObject.Parse(sent)["state"]!.Value<string>());
            // A signature nobody sent, whose blockhash the network would no longer take, is gone for good.
            var gone = await http.GetStringAsync($"/plugins/solana/pay/{solUsdcInvoice.Id}/USDC-SOLANA/sent?signature={FakeSolanaNode.Signature("never sent")}&lastValidBlockHeight=1");
            Assert.Equal("gone", JObject.Parse(gone)["state"]!.Value<string>());
            Assert.Equal(System.Net.HttpStatusCode.BadRequest,
                (await http.GetAsync($"/plugins/solana/pay/{solUsdcInvoice.Id}/USDC-SOLANA/sent?signature=not-a-signature")).StatusCode);
            solana.FinalizedLag = 0;
            solana.AddSlots(10);
            await Eventually(async () => (await api.GetInvoice(solUsdcInvoice.Id)).Status == InvoiceStatus.Settled, "the USDC on Solana invoice did not settle");
            var solUsdcPayment = Assert.Single((await api.GetInvoicePaymentMethods(solUsdcInvoice.Id)).Single().Payments);
            Assert.Equal(10m, solUsdcPayment.Value);
            Assert.StartsWith(solUsdcTx, solUsdcPayment.Id);

            // With the address-only link no wallet can add a reference, so the invoice reserves an address and any transfer to it counts.
            await api.UpdateStorePaymentMethod(store.Id, "SOL-SOLANA",
                new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["addresses"] = new JArray(SolanaSpare), ["paymentLinkFormat"] = 2 } });
            var solPlainInvoice = await CreateInvoice(api, store.Id, "SOL-SOLANA", "SOL", 0.25m);
            var solPlainPrompt = Assert.Single(await api.GetInvoicePaymentMethods(solPlainInvoice.Id));
            Assert.Equal(SolanaSpare, solPlainPrompt.Destination);
            Assert.Equal(SolanaSpare, solPlainPrompt.PaymentLink);
            // Without a reference there is nothing for the pay page to put into a transfer: no page, and no button to it.
            var solPlainModel = JObject.Parse(await http.GetStringAsync($"/i/{solPlainInvoice.Id}/status?paymentMethodId=SOL-SOLANA"));
            Assert.Equal(SolanaSpare, solPlainModel["invoiceBitcoinUrl"]!.Value<string>());
            Assert.False(solPlainModel["showPayInWalletButton"]!.Value<bool>());
            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await http.GetAsync($"/plugins/solana/pay/{solPlainInvoice.Id}/SOL-SOLANA")).StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Prepare(solPlainInvoice.Id, "SOL-SOLANA", SolanaPayer)).Status);
            await Assert.ThrowsAsync<GreenfieldAPIException>(() => CreateInvoice(api, store.Id, "SOL-SOLANA", "SOL", 0.25m));   // the one address is reserved
            solana.AddSolTransfer(out var solPlainTx, SolanaPayer, SolanaSpare, 250_000_000);
            solana.AddSlots(10);
            await Eventually(async () => (await api.GetInvoice(solPlainInvoice.Id)).Status == InvoiceStatus.Settled, "the address-only Solana invoice did not settle");
            Assert.StartsWith(solPlainTx, Assert.Single((await api.GetInvoicePaymentMethods(solPlainInvoice.Id)).Single().Payments).Id);
            Assert.Equal(InvoiceStatus.New, (await api.GetInvoice(solInvoice.Id)).Status);

            // A failed transaction and a transfer to an address nobody reserved change nothing.
            neo.AddBlock(out _, Payer, secondPrompt.Destination, 150_000_000, halt: false);
            neox.AddBlock(out _, EvmPayer, "0x1111111111111111111111111111111111111111", BigInteger.Parse("1500000000000000000"));
            await Eventually(async () => (await states.Get("Chains.NEO.Listener"))?.LastBlockIndex >= neo.Tip, "the Neo N3 listener did not reach the tip");
            await Eventually(async () => (await states.Get("Chains.NEOX.Listener"))?.LastBlockIndex >= neox.Tip, "the Neo X listener did not reach the tip");
            Assert.Equal(InvoiceStatus.New, (await api.GetInvoice(second.Id)).Status);

            // A node of another network is not read. The Neo N3 node now answers as mainnet where this server expects
            // the testnet, and a transfer to the open invoice's address is on it: the listener keeps its place and
            // records nothing. When the node answers for the right network again, the listener goes on from where it
            // stopped and finds the payment.
            neoRpc.VerifyNetworkEvery = TimeSpan.Zero;
            neo.NetworkMagic = 860833102;
            await Eventually(async () =>
            {
                await neoRpc.UpdateSummary("NEO", CancellationToken.None);
                return !neoRpc.IsAvailable("NEO") && neoRpc.Summaries["NEO"].Error?.Contains("860833102") is true;
            }, "the Neo N3 node of another network was not noticed");
            // A turn that began before the node changed is over within these seconds; the next one asks the node first.
            await Task.Delay(TimeSpan.FromSeconds(3));
            var keptAt = (await states.Get("Chains.NEO.Listener"))!.LastBlockIndex;
            neo.AddBlock(out var refusedTx, Payer, secondPrompt.Destination, 150_000_000);
            await Task.Delay(TimeSpan.FromSeconds(4));
            Assert.Equal(InvoiceStatus.New, (await api.GetInvoice(second.Id)).Status);
            Assert.Equal(keptAt, (await states.Get("Chains.NEO.Listener"))!.LastBlockIndex);
            Assert.True(keptAt < neo.Tip, "the transfer's block must still be ahead of the checkpoint");
            neo.NetworkMagic = 894710606;
            await Eventually(async () => (await api.GetInvoice(second.Id)).Status == InvoiceStatus.Settled, "the payment was not found once the node answered for the right network again");
            Assert.StartsWith(refusedTx!, Assert.Single((await api.GetInvoicePaymentMethods(second.Id)).Single().Payments).Id);
            neoRpc.VerifyNetworkEvery = TimeSpan.FromMinutes(1);
            await Eventually(async () =>
            {
                await neoRpc.UpdateSummary("NEO", CancellationToken.None);
                return neoRpc.IsAvailable("NEO");
            }, "Neo N3 did not become available again");

            // A checkpoint that stands far past a node's newest block. While that block is an old one, the node counts
            // as behind its chain: the listener waits for it and leaves the checkpoint alone, because a node that is
            // catching up gets there by itself, and following it down would mean reading its whole way up again.
            // The pages say what stands where, and no invoice is offered.
            neox.ClockOffset = TimeSpan.FromHours(-1);
            neox.AddBlock();
            neox.ClockOffset = TimeSpan.Zero;
            await Eventually(async () => (await states.Get("Chains.NEOX.Listener"))?.LastBlockIndex >= neox.Tip, "the Neo X listener did not reach the new block");
            var wrongCheckpoint = neox.Tip + 1_000_000;
            await states.Save("Chains.NEOX.Listener", new ListenerState { LastBlockIndex = wrongCheckpoint, UpdatedAt = DateTimeOffset.UtcNow });
            await Eventually(async () =>
            {
                await neoRpc.UpdateSummary("NEOX", CancellationToken.None);
                return !neoRpc.IsAvailable("NEOX") && neoRpc.Summaries["NEOX"].Error?.Contains("past the node's newest block") is true;
            }, "a checkpoint past the chain was not shown as a node problem");
            // The listener takes a turn within a second of the change, and its next one a quarter of a minute later.
            await Task.Delay(TimeSpan.FromSeconds(4));
            Assert.Equal(wrongCheckpoint, (await states.Get("Chains.NEOX.Listener"))!.LastBlockIndex);
            // The health check is asked once more, so that what the invoice below meets is of this moment and not of a refresh that was under way when the checkpoint changed.
            await neoRpc.UpdateSummary("NEOX", CancellationToken.None);
            await Assert.ThrowsAsync<GreenfieldAPIException>(() => CreateInvoice(api, store.Id, "GAS-NEOX", "GAS", 0.5m));

            // A node whose newest block was made now is up to date, so the checkpoint is the one that is wrong: it
            // was written for another chain. The listener would wait for this chain to grow that high; it starts
            // again at the newest block, and the next payment is found as before.
            neox.AddBlock();
            await Eventually(async () => (await states.Get("Chains.NEOX.Listener"))!.LastBlockIndex <= neox.Tip, "the Neo X listener stayed at a checkpoint past the chain");
            await Eventually(async () =>
            {
                await neoRpc.UpdateSummary("NEOX", CancellationToken.None);
                return neoRpc.IsAvailable("NEOX");
            }, "Neo X did not become available again");
            var restartedInvoice = await CreateInvoice(api, store.Id, "GAS-NEOX", "GAS", 0.5m);
            var restartedPrompt = Assert.Single(await api.GetInvoicePaymentMethods(restartedInvoice.Id));
            neox.AddBlock(out var restartedTx, EvmPayer, restartedPrompt.Destination, BigInteger.Parse("500000000000000000"));
            await Eventually(async () => (await api.GetInvoice(restartedInvoice.Id)).Status == InvoiceStatus.Settled, "the Neo X invoice after the checkpoint was corrected did not settle");
            Assert.StartsWith(restartedTx!, Assert.Single((await api.GetInvoicePaymentMethods(restartedInvoice.Id)).Single().Payments).Id);

            // Rows of invoices that can no longer be paid are swept by the end of the payment window stored with each claim.
            // No row of this run is old enough to be swept, so read the stored value here the way the sweep does: every
            // claim must carry a time PostgreSQL understands, or the query fails.
            await using (var probe = new NpgsqlConnection(builder.ConnectionString))
            {
                await probe.OpenAsync();
                await using var windows = new NpgsqlCommand(
                    """SELECT count(*) FROM "Settings" WHERE starts_with("Id", 'Chains.') AND ("Value"->>'MonitoringExpiration')::timestamptz > now()""", probe);
                var open = (long)(await windows.ExecuteScalarAsync())!;
                Assert.True(open >= 20, $"only {open} claims carry the end of their payment window");
                // Every address an invoice reserved in this run is marked with the newest block that was there
                // when it was taken, which is what tells its payment from an older transfer.
                await using var marks = new NpgsqlCommand(
                    """SELECT count(*), count("Value"->>'AfterBlock') FROM "Settings" WHERE "Id" LIKE 'Chains.%.Address.%'""", probe);
                await using var counted = await marks.ExecuteReaderAsync();
                Assert.True(await counted.ReadAsync());
                var (reserved, marked) = (counted.GetInt64(0), counted.GetInt64(1));
                Assert.True(reserved >= 12, $"only {reserved} reserved addresses were found");
                Assert.Equal(reserved, marked);
            }

            // The pages as an administrator sees them in a browser, signed in through the login form like the demo
            // recorder: each must render, with what the plugin has to say on it.
            using (var browser = new HttpClient(new HttpClientHandler { CookieContainer = new System.Net.CookieContainer(), AllowAutoRedirect = false }) { BaseAddress = new Uri(address) })
            {
                var loginForm = await browser.GetStringAsync("/login");
                var antiforgery = System.Text.RegularExpressions.Regex.Match(loginForm, "name=\"__RequestVerificationToken\"[^>]*\\svalue=\"([^\"]+)\"").Groups[1].Value;
                Assert.True(antiforgery.Length > 0, "the login form carries no antiforgery token");
                var signedIn = await browser.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["Email"] = email,
                    ["Password"] = password,
                    ["Method"] = "Password",
                    ["RememberMe"] = "false",
                    ["__RequestVerificationToken"] = antiforgery,
                }));
                Assert.Equal(System.Net.HttpStatusCode.Redirect, signedIn.StatusCode);

                async Task<string> Page(string path)
                {
                    var response = await browser.GetAsync(path);
                    var html = await response.Content.ReadAsStringAsync();
                    Assert.True(response.StatusCode == System.Net.HttpStatusCode.OK, $"{path} answered {(int)response.StatusCode} {response.Headers.Location}: {html[..Math.Min(html.Length, 800)]}");
                    return html;
                }

                // The store page of NEO says that NEO is counted whole; the one of GAS does not.
                Assert.Contains("NEO cannot be divided", await Page($"/stores/{store.Id}/neo/NEO-NEO"));
                Assert.DoesNotContain("cannot be divided", await Page($"/stores/{store.Id}/neo/GAS-NEO"));
                // The store page of the token with the wrong decimals says why it takes no invoices.
                Assert.Contains("it is counted with 6 decimals", await Page($"/stores/{store.Id}/neo/SHORT-NEO"));
                // The server page lists what is in force and where it came from, and names the entry that was left out.
                var neoServerPage = await Page("/server/neo/NEO");
                Assert.Contains("NEO_TOKENS has an entry that cannot be used", neoServerPage);
                Assert.Contains("not-a-token", neoServerPage);
                Assert.Contains("TKN-NEO", neoServerPage);
                Assert.Contains("built in", neoServerPage);
                Assert.Contains("BTCPAY_NEO_TOKENS", neoServerPage);
                var neoxServerPage = await Page("/server/neo/NEOX");
                Assert.Contains("XUSD-NEOX", neoxServerPage);
                Assert.DoesNotContain("has an entry that cannot be used", neoxServerPage);
                // The invoice page lists the NEO payment with its whole amount.
                var invoicePage = await Page($"/invoices/{wholeInvoice.Id}");
                Assert.Contains("neo-payment-details", invoicePage);
                Assert.Contains("3 NEO", invoicePage);
                // Another plugin's store page, with a token whose contract BSC_USDT_CONTRACT named and the chain confirmed.
                var bscStorePage = await Page($"/stores/{store.Id}/bnbchain/USDT-BSC");
                Assert.Contains("USDT on BNB Smart Chain (testnet) payment settings", bscStorePage);
                Assert.DoesNotContain("it is counted with", bscStorePage);
            }

            await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            host.Dispose();
        }

        // After a restart the payments are still there and the listeners resume from their cursors.
        host = BuildHost();
        await host.StartWithTasksAsync().WaitAsync(TimeSpan.FromMinutes(3));
        try
        {
            var address = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var (email, password) = await CreateAdmin(host);
            var api = new BTCPayServerClient(new Uri(address), email, password);
            Assert.Equal(InvoiceStatus.Settled, (await api.GetInvoice(invoiceId)).Status);
            Assert.Equal(InvoiceStatus.Settled, (await api.GetInvoice(neoxInvoiceId)).Status);
            Assert.Equal(InvoiceStatus.Settled, (await api.GetInvoice(usdtInvoiceId)).Status);
            Assert.Equal(InvoiceStatus.Settled, (await api.GetInvoice(nearInvoiceId)).Status);
            Assert.Equal(InvoiceStatus.Settled, (await api.GetInvoice(arcInvoiceId)).Status);
            Assert.Equal(InvoiceStatus.Settled, (await api.GetInvoice(solanaInvoiceId)).Status);
            var states = host.Services.GetRequiredService<ChainStateStore>();
            var neoxState = await states.Get("Chains.NEOX.Listener");
            Assert.NotNull(neoxState);
            Assert.True(neoxState.LastBlockIndex >= neox.Tip - 1);
            var bscState = await states.Get("Chains.BSC.Listener");
            Assert.NotNull(bscState);
            Assert.True(bscState.LastBlockIndex >= bsc.Tip - 7, $"BSC cursor {bscState.LastBlockIndex} is too far behind tip {bsc.Tip}");
            var nearState = await states.Get("Chains.NEAR.Listener");
            Assert.NotNull(nearState);
            Assert.True(nearState.LastBlockIndex >= near.Tip - 1, $"NEAR cursor {nearState.LastBlockIndex} is behind tip {near.Tip}");
            var arcState = await states.Get("Chains.ARC.Listener");
            Assert.NotNull(arcState);
            Assert.True(arcState.LastBlockIndex >= arc.Tip - 2, $"Arc cursor {arcState.LastBlockIndex} is too far behind tip {arc.Tip}");
            var solanaState = await states.Get("Chains.SOLANA.Listener");
            Assert.NotNull(solanaState);
            Assert.True(solanaState.LastBlockIndex >= (long)solana.Slot - 20, $"Solana cursor {solanaState.LastBlockIndex} is too far behind slot {solana.Slot}");
            await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            host.Dispose();
        }
    }

    static Task<Client.Models.InvoiceData> CreateInvoice(BTCPayServerClient api, string storeId, string paymentMethodId, string currency, decimal amount) =>
        api.CreateInvoice(storeId, new CreateInvoiceRequest
        {
            Currency = currency,
            Amount = amount,
            Checkout = new InvoiceDataBase.CheckoutOptions
            {
                PaymentMethods = [paymentMethodId],
                LazyPaymentMethods = false,
                SpeedPolicy = SpeedPolicy.HighSpeed,
                Expiration = TimeSpan.FromHours(1),
            },
        });

    /// <summary>What an ERC-20 contract answers when asked for its symbol or its decimals; any other call reverts.</summary>
    static string? Erc20Answer(string data, string symbol, int decimals) => data switch
    {
        "0x95d89b41" => "0x" + 32.ToString("x64") + symbol.Length.ToString("x64") + Convert.ToHexStringLower(System.Text.Encoding.ASCII.GetBytes(symbol)).PadRight(64, '0'),
        "0x313ce567" => "0x" + decimals.ToString("x64"),
        _ => null,
    };

    /// <summary>The Solana Pay reference at the end of a checkout link that starts as expected.</summary>
    static string Reference(string? link, string expectedStart)
    {
        const string Marker = "&reference=";
        Assert.NotNull(link);
        Assert.StartsWith(expectedStart, link);
        var cut = link.LastIndexOf(Marker, StringComparison.Ordinal);
        Assert.True(cut > 0, $"'{link}' carries no reference");
        var reference = link[(cut + Marker.Length)..];
        Assert.True(SolanaAddress.TryNormalize(reference, out _), $"'{reference}' is not a Solana Pay reference");
        return reference;
    }

    static async Task<(string Email, string Password)> CreateAdmin(IHost host)
    {
        var email = $"watcher-{Guid.NewGuid():N}@example.test";
        var password = Guid.NewGuid().ToString("N") + "!Aa9";
        using var scope = host.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        if (!await roles.RoleExistsAsync(Roles.ServerAdmin))
            Assert.True((await roles.CreateAsync(new IdentityRole(Roles.ServerAdmin))).Succeeded);
        var user = new ApplicationUser { UserName = email, Email = email, EmailConfirmed = true };
        user.SetBlob(new UserBlob { AllowGreenfieldBasicAuth = true });
        Assert.True((await users.CreateAsync(user, password)).Succeeded);
        Assert.True((await users.AddToRoleAsync(user, Roles.ServerAdmin)).Succeeded);
        return (email, password);
    }

    static async Task Eventually(Func<Task<bool>> condition, string failure, int timeoutSeconds = 90)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition())
                return;
            await Task.Delay(500);
        }
        Assert.Fail(failure);
    }

    internal static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BTCPayServer.Plugins.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Cannot locate the plugin checkout.");
    }
}
