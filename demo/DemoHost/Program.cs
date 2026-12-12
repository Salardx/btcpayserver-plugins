// Runs BTCPay Server in-process with all eight plugins loaded, on a fresh PostgreSQL database, with BTCPay's network set to
// regtest (the plugins read that as "testnet": NEAR testnet, Neo N3 testnet, Neo X testnet, BNB Smart Chain testnet, Solana
// devnet, Arc testnet, Avalanche Fuji, Flare Coston2, IoTeX testnet).
// An admin user is created and its credentials are printed and written to demo-host.json, for the recorder or for a
// person who wants to click through the plugins. No Bitcoin node, no NBXplorer: the chains come from public nodes.
// Webhooks may be sent to 127.0.0.1 (BTCPay's ssrfexceptions setting), so a receiver on this machine gets them.
//
//   DEMO_POSTGRES=Host=127.0.0.1;Port=5432;Username=postgres   (a user that may create databases; required)
//   DEMO_PORT=14142                                              (optional)
//   NEAR_JSONRPC_URI, NEO_JSONRPC_URI, ...                       (optional node overrides, as in the README)
//   DEMO_FAKE_NEO=1                                              (optional: Neo N3 is a fake chain in this process, see below)
//
// With DEMO_FAKE_NEO=1 the plugin reads Neo N3 from a fake node in this process instead of the public testnet
// (FakeNeoChain.cs): a block every three seconds, and a transfer of GAS or NEO is one POST to the control address, port
// DEMO_PORT + 1, which demo-host.json names as "fakeNeo". No coins and no testnet: for trying an integration, and for the
// integrator samples' run in CI (samples/README.md).
//
// Stop it with Ctrl+C; the database it created is left behind for inspection.
using System.Text.Json;
using BTCPayServer;
using BTCPayServer.Data;
using BTCPayServer.Hosting;
using BTCPayServer.Plugins.Arc;
using BTCPayServer.Plugins.Avalanche;
using BTCPayServer.Plugins.BNBChain;
using BTCPayServer.Plugins.Flare;
using BTCPayServer.Plugins.IoTeX;
using BTCPayServer.Plugins.NEAR;
using BTCPayServer.Plugins.Neo;
using BTCPayServer.Plugins.Solana;
using DemoHost;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

var connectionString = Environment.GetEnvironmentVariable("DEMO_POSTGRES");
if (string.IsNullOrWhiteSpace(connectionString))
{
    Console.Error.WriteLine("Set DEMO_POSTGRES to a PostgreSQL connection string whose user may create databases.");
    return 2;
}
var port = int.TryParse(Environment.GetEnvironmentVariable("DEMO_PORT"), out var p) ? p : 14142;
var url = $"http://127.0.0.1:{port}";

var root = RepositoryRoot();
var database = "watcher_demo_" + Guid.NewGuid().ToString("N")[..12];
var builder = new NpgsqlConnectionStringBuilder(connectionString);
await using (var admin = new NpgsqlConnection(builder.ConnectionString))
{
    await admin.OpenAsync();
    await using var create = new NpgsqlCommand($"CREATE DATABASE {database}", admin);
    await create.ExecuteNonQueryAsync();
}
builder.Database = database;

var data = Path.Combine(root, "artifacts", "demo-host", database);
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
    ["disable-registration"] = "false",
    // Webhooks may go to this machine: BTCPay Server's SSRF protection refuses loopback addresses unless they are named
    // here, and a webhook receiver in a test (the integrator samples') listens on 127.0.0.1.
    ["ssrfexceptions"] = "127.0.0.1",
    ["DEBUG_PLUGINS"] = string.Join(";", typeof(NeoPlugin).Assembly.Location, typeof(BNBChainPlugin).Assembly.Location, typeof(NEARPlugin).Assembly.Location,
        typeof(SolanaPlugin).Assembly.Location, typeof(ArcPlugin).Assembly.Location, typeof(AvalanchePlugin).Assembly.Location, typeof(FlarePlugin).Assembly.Location,
        typeof(IoTeXPlugin).Assembly.Location),
};
// Node overrides ({CHAIN}_JSONRPC_URI), token contracts ({CHAIN}_{CURRENCY}_CONTRACT) and further tokens ({CHAIN}_TOKENS,
// which the Neo chains read) pass through from the environment.
foreach (var chain in new[] { "NEAR", "NEO", "NEOX", "BSC", "SOLANA", "ARC", "AVAXC", "FLARE", "IOTEX" })
    foreach (var setting in new[] { "JSONRPC_URI", "USDT_CONTRACT", "USDC_CONTRACT", "EURC_CONTRACT", "USDT0_CONTRACT", "FXRP_CONTRACT", "BNEO_CONTRACT", "TOKENS" })
        if (Environment.GetEnvironmentVariable($"{chain}_{setting}") is { Length: > 0 } value)
            config[$"{chain}_{setting}"] = value;
await using var fakeNeo = Environment.GetEnvironmentVariable("DEMO_FAKE_NEO") == "1" ? new FakeNeoChain(port + 1) : null;
if (fakeNeo is not null)
    config["NEO_JSONRPC_URI"] = fakeNeo.NodeUrl;

var host = Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
    .UseEnvironment("Development")
    .UseContentRoot(Path.Combine(root, "submodules", "btcpayserver", "BTCPayServer"))
    .ConfigureAppConfiguration(b => b.AddInMemoryCollection(config))
    .ConfigureLogging(b => b.ClearProviders().AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning)
        .AddFilter("BTCPayServer.Plugins.Chains", LogLevel.Information)
        .AddFilter("NeoPaymentWatcher", LogLevel.Information))
    .ConfigureWebHostDefaults(web => web.UseKestrel().UseUrls(url).UseStartup<Startup>())
    .Build();

await host.StartWithTasksAsync();
var (email, password) = await CreateAdmin(host);
var credentials = new { url, email, password, database, fakeNeo = fakeNeo?.ControlUrl };
Console.WriteLine($"BTCPAY_URL={url}");
Console.WriteLine($"BTCPAY_EMAIL={email}");
Console.WriteLine($"BTCPAY_PASSWORD={password}");
if (fakeNeo is not null)
    Console.WriteLine($"Neo N3 is a fake chain here. Pay an invoice with: curl -X POST {fakeNeo.ControlUrl}neo/transfer -d '{{\"to\":\"N...\",\"amount\":\"1.5\",\"asset\":\"GAS\"}}'");
await File.WriteAllTextAsync(Path.Combine(Directory.GetCurrentDirectory(), "demo-host.json"), JsonSerializer.Serialize(credentials));
Console.WriteLine("BTCPay Server is up with the Neo, BNB Chain, NEAR, Solana, Arc, Avalanche, Flare and IoTeX plugins. Press Ctrl+C to stop.");
await host.WaitForShutdownAsync();
return 0;

static async Task<(string Email, string Password)> CreateAdmin(IHost host)
{
    var email = $"demo-{Guid.NewGuid():N}@example.test";
    var password = Guid.NewGuid().ToString("N") + "!Aa9";
    using var scope = host.Services.CreateScope();
    var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
    if (!await roles.RoleExistsAsync(Roles.ServerAdmin))
        Ensure((await roles.CreateAsync(new IdentityRole(Roles.ServerAdmin))).Succeeded, "creating the admin role");
    var user = new ApplicationUser { UserName = email, Email = email, EmailConfirmed = true };
    user.SetBlob(new UserBlob { AllowGreenfieldBasicAuth = true });
    Ensure((await users.CreateAsync(user, password)).Succeeded, "creating the admin user");
    Ensure((await users.AddToRoleAsync(user, Roles.ServerAdmin)).Succeeded, "making the user an admin");
    return (email, password);
}

static void Ensure(bool ok, string what)
{
    if (!ok)
        throw new InvalidOperationException($"BTCPay Server refused {what}.");
}

static string RepositoryRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BTCPayServer.Plugins.slnx")))
        dir = dir.Parent;
    return dir?.FullName ?? throw new InvalidOperationException("Cannot locate the plugin checkout.");
}
