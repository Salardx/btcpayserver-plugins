// Records the Neo plugin's payment flow in a browser, against a BTCPay Server started by DemoHost (or any BTCPay
// Server with the plugin, on testnet): a store is created over the Greenfield API, and up to three invoices are opened
// in the checkout and paid with real testnet transfers: GAS on Neo N3 (pay-neo.mjs), NEO on Neo N3 (pay-neo.mjs, whole
// NEO), and GAS on Neo X (pay-evm.mjs on the Neo X testnet). Each checkout turns paid by itself and the invoice's
// payment list is shown. One page, one video (webm) plus screenshots, under out/.
//
//   BTCPAY_URL, BTCPAY_EMAIL, BTCPAY_PASSWORD   or DEMO_HOST_FILE pointing at DemoHost's demo-host.json (default: ./demo-host.json)
//   NEO_SHOP                                    the Neo N3 addresses that receive, separated by a comma: two for the NEO invoice too
//   NEO_PAYER_KEY                               the Neo N3 payer's testnet key (WIF), for pay-neo.mjs
//   EVM_SHOP, EVM_PAYER_KEY                     optional: a Neo X address that receives and the Neo X payer's testnet key, for the GAS invoice on Neo X
//
// An address rests for a quarter of an hour after a payment before another invoice may take it, and on Neo N3 the GAS
// and NEO invoices draw on the same addresses, so the NEO invoice needs a second one. An invoice is left out, and the
// log says why, when its payer holds too little or the addresses are missing.
import { spawn } from "node:child_process";
import { existsSync, mkdirSync, readFileSync, renameSync, writeFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { chromium } from "playwright";

const NEO_X_TESTNET = { chainId: "12227332", rpc: "https://neoxt4seed1.ngd.network" };
const EXPLORERS = {
  n3: "https://dora.coz.io/transaction/neo3/testnet/{tx}",
  neox: "https://xt4scan.ngd.network/tx/{tx}",
};

const here = dirname(fileURLToPath(import.meta.url));
const hostFile = process.env.DEMO_HOST_FILE ?? join(process.cwd(), "demo-host.json");
const hostInfo = existsSync(hostFile) ? JSON.parse(readFileSync(hostFile, "utf8")) : {};
const base = (process.env.BTCPAY_URL ?? hostInfo.url ?? "").replace(/\/$/, "");
const email = process.env.BTCPAY_EMAIL ?? hostInfo.email;
const password = process.env.BTCPAY_PASSWORD ?? hostInfo.password;
const list = (value) => [...new Set((value ?? "").split(",").map((entry) => entry.trim()).filter(Boolean))];
const n3Shops = list(process.env.NEO_SHOP);
const neoXShops = list(process.env.EVM_SHOP).filter((address, index, all) => all.findIndex((other) => other.toLowerCase() === address.toLowerCase()) === index);
if (!base || !email || !password || n3Shops.length === 0 || !process.env.NEO_PAYER_KEY) {
  console.error("record-neo.mjs needs BTCPAY_URL/EMAIL/PASSWORD (or demo-host.json), NEO_SHOP and NEO_PAYER_KEY");
  process.exit(2);
}
const out = join(here, "out", new Date().toISOString().replace(/[:.]/g, "-"));
mkdirSync(out, { recursive: true });
const log = (...a) => console.log(new Date().toISOString().slice(11, 19), ...a);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const authorization = "Basic " + Buffer.from(`${email}:${password}`).toString("base64");
async function api(method, path, body) {
  const response = await fetch(base + path, {
    method,
    headers: { Authorization: authorization, "Content-Type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (!response.ok) throw new Error(`${method} ${path} -> ${response.status} ${await response.text()}`);
  return response.status === 204 ? null : response.json();
}

/**
 * The payment method becomes available once the listener has reached the tip, up to two minutes after it is enabled;
 * until then BTCPay answers 400 ("payment method unavailable") or leaves the method out of the invoice. Keep asking.
 */
async function invoiceWhenReady(paymentMethodId, currency, amount) {
  for (let attempt = 1; attempt <= 40; attempt++) {
    let invoice;
    try {
      invoice = await api("POST", `/api/v1/stores/${store.id}/invoices`, {
        amount,
        currency,
        checkout: { paymentMethods: [paymentMethodId], lazyPaymentMethods: false, expirationMinutes: 30 },
      });
    } catch (error) {
      if (!/-> 400 /.test(String(error))) throw error;
      log(`${paymentMethodId} not available yet (attempt ${attempt}); waiting`);
      await sleep(6000);
      continue;
    }
    const methods = await api("GET", `/api/v1/stores/${store.id}/invoices/${invoice.id}/payment-methods`);
    const method = methods.find((m) => m.paymentMethodId === paymentMethodId);
    if (method) return { invoice, method };
    log(`${paymentMethodId} missing from the invoice (attempt ${attempt}); waiting`);
    await api("DELETE", `/api/v1/stores/${store.id}/invoices/${invoice.id}`).catch(() => {});
    await sleep(6000);
  }
  throw new Error(`${paymentMethodId} never became available`);
}

/** Runs a payer script and returns the JSON line it prints. */
function run(script, args, env) {
  return new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [join(here, script), ...args], { env: { ...process.env, ...env }, stdio: ["ignore", "pipe", "inherit"] });
    let output = "";
    child.stdout.on("data", (d) => (output += d));
    child.on("close", (code) => (code === 0 ? resolve(JSON.parse(output.trim().split("\n").pop())) : reject(new Error(`${script} exited with ${code}`))));
  });
}
const neoXEnv = { EVM_CHAIN_ID: NEO_X_TESTNET.chainId, EVM_RPC: process.env.NEOX_RPC || NEO_X_TESTNET.rpc };
const payN3 = (args) => run("pay-neo.mjs", args, {});
const payNeoX = (args) => run("pay-evm.mjs", args, neoXEnv);

// What the payers hold decides which invoices are recorded; the fees are a few hundredths of a GAS at most.
const n3 = await payN3(["--show", "balances"]);
log(`Neo N3 payer ${n3.payer} holds ${n3.gas} GAS and ${n3.neo} NEO`);
const withNeoX = neoXShops.length > 0 && /^0x[0-9a-fA-F]{64}$/.test(process.env.EVM_PAYER_KEY ?? "");
const neoX = withNeoX ? await payNeoX(["--show", "balances"]).catch((error) => (log("cannot read the Neo X payer:", String(error)), null)) : null;
if (neoX) log(`Neo X payer ${neoX.payer} holds ${neoX.coin} GAS`);

const steps = [];
if (Number(n3.gas) >= 0.15) steps.push({ chain: "n3", method: "GAS-NEO", currency: "GAS", amount: "0.1", payArgs: ["--asset", "GAS"], label: "GAS on Neo N3" });
else log("the Neo N3 payer holds too little GAS for the GAS invoice (wants 0.15 with the fees)");
if (Number(n3.neo) < 1) log("the Neo N3 payer holds no whole NEO; recording without the NEO invoice");
else if (Number(n3.gas) < 0.05) log("the Neo N3 payer holds too little GAS for the NEO transfer's fees (wants 0.05); recording without the NEO invoice");
else if (steps.length > 0 && n3Shops.length < 2) log("NEO_SHOP names one address, and it rests after the GAS payment; recording without the NEO invoice");
else steps.push({ chain: "n3", method: "NEO-NEO", currency: "NEO", amount: "1", payArgs: ["--asset", "NEO"], label: "NEO on Neo N3" });
if (neoX && Number(neoX.coin) >= 0.06) steps.push({ chain: "neox", method: "GAS-NEOX", currency: "GAS", amount: "0.05", payArgs: [], label: "GAS on Neo X" });
else if (withNeoX) log("the Neo X payer holds too little GAS (wants 0.06 with the fees); recording without the Neo X invoice");
if (steps.length === 0) {
  console.error("nothing to record: the payers hold too little (see above)");
  process.exit(1);
}

log("creating the store");
const store = await api("POST", "/api/v1/stores", { name: "Neo demo store" });
for (const method of new Set(steps.map((step) => step.method)))
  await api("PUT", `/api/v1/stores/${store.id}/payment-methods/${method}`, { enabled: true, config: { addresses: method === "GAS-NEOX" ? neoXShops : n3Shops } });

// The first invoice waits for the listener before the browser opens, so the recording has no dead time.
log(`invoice for ${steps[0].amount} ${steps[0].label}`);
steps[0].ready = await invoiceWhenReady(steps[0].method, steps[0].currency, steps[0].amount);

const browser = await chromium.launch();
const context = await browser.newContext({
  viewport: { width: 1280, height: 720 },
  recordVideo: { dir: out, size: { width: 1280, height: 720 } },
});
const page = await context.newPage();
let shots = 0;
const shot = async (name) => page.screenshot({ path: join(out, `${String(++shots).padStart(2, "0")}-${name}.png`) });
const summary = { base, preset: "neo", store: store.id, payments: [] };

try {
  log("logging in");
  await page.goto(`${base}/login`);
  await page.fill("#Email", email);
  await page.fill("#Password", password);
  await page.click("#LoginButton");
  await page.waitForLoadState("networkidle");

  log("store settings");
  await page.goto(`${base}/stores/${store.id}/neo/${steps[0].method}`);
  await page.getByText("payment settings").first().waitFor();
  await sleep(2500);
  await shot(`store-neo-settings`);

  for (const step of steps) {
    if (!step.ready) {
      log(`invoice for ${step.amount} ${step.label}`);
      step.ready = await invoiceWhenReady(step.method, step.currency, step.amount);
    }
    const { invoice, method } = step.ready;
    const name = step.method.toLowerCase();
    await page.goto(`${base}/i/${invoice.id}`);
    await page.waitForSelector("#Checkout .qr-container", { timeout: 60000 });
    await sleep(3000);
    await shot(`checkout-${name}`);

    log(`sending ${method.due} ${step.label} on testnet to`, method.destination);
    const payArgs = ["--to", method.destination, "--amount", String(method.due), ...step.payArgs];
    const payment = step.chain === "n3" ? await payN3(payArgs) : await payNeoX(payArgs);
    const sentAt = Date.now();
    log("sent", payment.hash, "in block", payment.height);

    // The checkout is open while the listener records the payment; it turns to "Invoice Paid" by itself.
    await page.waitForSelector("#settled", { timeout: 150000 });
    const seconds = Math.round((Date.now() - sentAt) / 100) / 10;
    log(`checkout paid ${seconds} s after the transaction was in a block`);
    summary.payments.push({
      invoice: invoice.id, method: step.method, invoiced: `${step.amount} ${step.currency}`, paid: `${method.due} ${step.currency}`,
      ...payment, explorer: EXPLORERS[step.chain].replace("{tx}", payment.hash), paidAfterSeconds: seconds,
    });
    await sleep(2500);
    await shot(`checkout-paid-${name}`);

    await page.goto(`${base}/invoices/${invoice.id}`);
    const payments = page.getByText("Neo payments").first();
    await payments.waitFor({ timeout: 30000 });
    await sleep(2000);
    await payments.scrollIntoViewIfNeeded();
    await sleep(3000);
    await shot(`invoice-${name}`);
  }
  summary.ok = true;
} catch (error) {
  summary.ok = false;
  summary.error = String(error);
  await shot("failure").catch(() => {});
  log("failed:", error);
} finally {
  const video = page.video();
  await context.close();
  await browser.close();
  if (video) {
    const path = await video.path();
    renameSync(path, join(out, "demo.webm"));
  }
  writeFileSync(join(out, "summary.json"), JSON.stringify(summary, null, 2));
  log("output in", out);
  process.exit(summary.ok ? 0 : 1);
}
