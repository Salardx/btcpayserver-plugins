// Runs the integrator samples against a real BTCPay Server with the Neo plugin, for CI. DemoHost must be up with
// DEMO_FAKE_NEO=1: its demo-host.json names the server, an admin login and the fake Neo N3 chain's control address.
//
// The harness makes a store with Neo N3 addresses for GAS and NEO, and an API key that may only create and view the
// store's invoices, as an integrator's would. Then, for each language: it starts the sample's webhook receiver,
// registers a webhook for it, and checks that a delivery with a wrong signature is refused; for GAS and for NEO it
// creates an invoice with the sample, pays it on the fake chain, waits for it with the sample, and checks the payment
// read back (transaction and amount) and the signed InvoiceSettled delivery that the receiver confirmed with the API.
//
//   node samples/ci/run.mjs [csharp] [javascript] [php]      all three by default; the C# sample must be built
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { randomBytes } from "node:crypto";
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { addressOf } from "../../demo/neo-n3.mjs";

const root = join(dirname(fileURLToPath(import.meta.url)), "..", "..");
const samples = join(root, "samples");
const host = JSON.parse(readFileSync(process.env.DEMO_HOST_FILE ?? join(root, "demo-host.json"), "utf8"));
assert.ok(host.fakeNeo, "DemoHost runs without its fake Neo N3 chain: start it with DEMO_FAKE_NEO=1");
const base = host.url.replace(/\/$/, "");
const admin = "Basic " + Buffer.from(`${host.email}:${host.password}`).toString("base64");
const log = (...a) => console.log(new Date().toISOString().slice(11, 19), ...a);
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

const LANGUAGES = {
  csharp: { port: 8091, command: ["dotnet", [join(samples, "csharp", "bin", "Debug", "net10.0", "NeoPayments.dll")]] },
  javascript: { port: 8092, command: ["node", [join(samples, "javascript", "neo-payments.mjs")]] },
  php: { port: 8093, command: ["php", [join(samples, "php", "neo-payments.php")]], receiver: ["php", ["-S", "127.0.0.1:8093", join(samples, "php", "webhook.php")]] },
};
const INVOICES = [
  { amount: "1.5", currency: "GAS", method: "GAS-NEO" },
  { amount: "1", currency: "NEO", method: "NEO-NEO" },
];
const languages = process.argv.slice(2).length > 0 ? process.argv.slice(2) : Object.keys(LANGUAGES);
for (const language of languages) assert.ok(LANGUAGES[language], `unknown language ${language}`);

async function api(method, path, body) {
  const response = await fetch(base + path, {
    method,
    headers: { Authorization: admin, "Content-Type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const text = await response.text();
  if (!response.ok) throw new Error(`${method} ${path} -> ${response.status} ${text}`);
  // Some calls answer 200 with no body (deleting a webhook), others 204.
  return text ? JSON.parse(text) : null;
}

/** Waits for a condition, up to a deadline. */
async function until(what, condition, ms) {
  const deadline = Date.now() + ms;
  for (;;) {
    const value = await condition();
    if (value) return value;
    if (Date.now() > deadline) throw new Error(`timed out: ${what}`);
    await sleep(1000);
  }
}

/** Runs a sample's command and returns the last JSON line it printed; a non-zero exit fails the run. */
function runSample(language, args, env) {
  const [command, prefix] = LANGUAGES[language].command;
  return new Promise((resolve, reject) => {
    const child = spawn(command, [...prefix, ...args], { env: { ...process.env, ...env }, stdio: ["ignore", "pipe", "pipe"] });
    let out = "";
    let err = "";
    child.stdout.on("data", (d) => (out += d));
    child.stderr.on("data", (d) => (err += d));
    child.on("error", reject);
    child.on("close", (code) => {
      if (code !== 0) return reject(new Error(`${language} ${args[0]} exited with ${code}: ${(err || out).trim()}`));
      const last = out.trim().split("\n").filter((line) => line.startsWith("{")).at(-1);
      try {
        resolve(JSON.parse(last));
      } catch {
        reject(new Error(`${language} ${args[0]} printed no JSON line: ${out.trim() || "(nothing)"}`));
      }
    });
  });
}

/** Starts a sample's webhook receiver and collects the JSON lines it prints. */
function startReceiver(language, env) {
  const { port, command, receiver } = LANGUAGES[language];
  const [program, args] = receiver ?? [command[0], [...command[1], "listen", String(port)]];
  const child = spawn(program, args, { env: { ...process.env, ...env }, stdio: ["ignore", "pipe", "pipe"] });
  const lines = [];
  let buffer = "";
  child.stdout.on("data", (d) => {
    buffer += d;
    for (let end = buffer.indexOf("\n"); end >= 0; end = buffer.indexOf("\n")) {
      const line = buffer.slice(0, end).trim();
      buffer = buffer.slice(end + 1);
      if (!line.startsWith("{")) continue;
      try {
        lines.push(JSON.parse(line));
      } catch {
        lines.push({ unparsed: line });
      }
    }
  });
  child.stderr.on("data", (d) => process.stderr.write(`[${language} receiver] ${d}`));
  return { child, lines, url: `http://127.0.0.1:${port}/` };
}

/** A transfer on the fake chain, as a customer's wallet would send it. */
async function pay(to, amount, asset) {
  const response = await fetch(new URL("neo/transfer", host.fakeNeo), {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ to, amount, asset }),
  });
  const reply = await response.json();
  if (!response.ok) throw new Error(`the fake transfer failed: ${response.status} ${JSON.stringify(reply)}`);
  return reply;
}

// Eight addresses: an address that took a paid invoice rests for a quarter of an hour, and the run pays six invoices.
// They are new on every run, because the rest holds across stores: a second run against the same DemoHost would
// otherwise find them all resting.
const pool = Array.from({ length: 8 }, () => addressOf(randomBytes(20)));
log("store with", pool.length, "Neo N3 addresses for GAS and NEO");
const store = await api("POST", "/api/v1/stores", { name: "Integrator samples" });
for (const method of new Set(INVOICES.map((invoice) => invoice.method)))
  await api("PUT", `/api/v1/stores/${store.id}/payment-methods/${method}`, { enabled: true, config: { addresses: pool } });
const key = await api("POST", "/api/v1/api-keys", {
  label: "integrator samples",
  permissions: [`btcpay.store.cancreateinvoice:${store.id}`, `btcpay.store.canviewinvoices:${store.id}`],
});

// The payment method is offered once the listener has reached the chain's tip; until then BTCPay Server refuses an
// invoice that has no other. A probe invoice is created until it gets an address, then marked invalid, which gives the
// address back at once.
let refusal = "no answer yet";
await until("GAS-NEO to become available", async () => {
  let probe;
  try {
    probe = await api("POST", `/api/v1/stores/${store.id}/invoices`, {
      amount: "1", currency: "GAS", checkout: { paymentMethods: ["GAS-NEO"], lazyPaymentMethods: false },
    });
  } catch (error) {
    if (!/-> 400 /.test(String(error))) throw error;
    refusal = error.message;
    return false;
  }
  const methods = await api("GET", `/api/v1/stores/${store.id}/invoices/${probe.id}/payment-methods`);
  await api("POST", `/api/v1/stores/${store.id}/invoices/${probe.id}/status`, { status: "Invalid" });
  return methods.some((method) => method.paymentMethodId === "GAS-NEO");
}, 180_000).catch((error) => {
  throw new Error(`${error.message}; the last refusal: ${refusal}`);
});
log("GAS-NEO is available");

const env = { BTCPAY_URL: base, BTCPAY_API_KEY: key.apiKey, BTCPAY_STORE_ID: store.id };
const receivers = [];
try {
  for (const language of languages) {
    const secret = randomBytes(16).toString("hex");
    const receiver = startReceiver(language, { ...env, BTCPAY_WEBHOOK_SECRET: secret });
    receivers.push(receiver);
    await until(`the ${language} receiver to listen`, () => fetch(receiver.url).then(() => true, () => false), 60_000);
    const webhook = await api("POST", `/api/v1/stores/${store.id}/webhooks`, {
      url: receiver.url, enabled: true, automaticRedelivery: false, authorizedEvents: { everything: true }, secret,
    });

    const forged = await fetch(receiver.url, {
      method: "POST",
      headers: { "Content-Type": "application/json", "BTCPay-Sig": "sha256=" + "00".repeat(32) },
      body: JSON.stringify({ type: "InvoiceSettled", invoiceId: "forged" }),
    });
    assert.equal(forged.status, 401, `${language}: a delivery with a wrong signature was not refused`);
    await until(`${language} to report the wrong signature`, () => receiver.lines.some((line) => line.signature === "invalid"), 10_000);

    for (const { amount, currency, method } of INVOICES) {
      const orderId = `ci-${language}-${currency.toLowerCase()}`;
      const created = await runSample(language, ["create", amount, currency, method, orderId], env);
      assert.equal(created.paymentMethodId, method, `${language}: payment method`);
      assert.ok(pool.includes(created.destination), `${language}: ${created.destination} is not one of the store's addresses`);
      assert.equal(Number(created.amount), Number(amount), `${language}: the amount due`);
      assert.ok(created.paymentLink?.startsWith(`neo:${created.destination}?`), `${language}: payment link ${created.paymentLink}`);
      assert.ok(created.checkoutLink?.startsWith(base), `${language}: checkout link ${created.checkoutLink}`);
      log(`${language}: invoice ${created.invoiceId} asks ${created.amount} ${currency} at ${created.destination}`);

      const transfer = await pay(created.destination, created.amount, currency);
      log(`${language}: paid on the fake chain, transaction ${transfer.txid} in block ${transfer.block}`);

      const result = await runSample(language, ["wait", created.invoiceId, "120"], env);
      assert.equal(result.status, "Settled", `${language}: invoice status`);
      assert.equal(result.payments.length, 1, `${language}: one payment`);
      assert.equal(result.payments[0].transaction, transfer.txid, `${language}: the payment's transaction`);
      assert.equal(Number(result.payments[0].value), Number(amount), `${language}: the payment's amount`);
      assert.equal(result.payments[0].paymentMethodId, method, `${language}: the payment's method`);

      const delivery = await until(`${language}: a signed InvoiceSettled delivery for ${created.invoiceId}`,
        () => receiver.lines.find((line) => line.event === "InvoiceSettled" && line.invoiceId === created.invoiceId), 60_000)
        .catch(async (error) => {
          // BTCPay Server keeps each delivery with its outcome: say what it saw, and what the receiver printed.
          const sent = await api("GET", `/api/v1/stores/${store.id}/webhooks/${webhook.id}/deliveries?count=10`).catch((e) => e.message);
          throw new Error(`${error.message}; BTCPay Server's deliveries: ${JSON.stringify(sent)}; the receiver printed: ${JSON.stringify(receiver.lines)}`);
        });
      assert.equal(delivery.signature, "valid", `${language}: the delivery's signature`);
      assert.equal(delivery.invoiceStatus, "Settled", `${language}: the invoice the receiver read back`);
      assert.equal(delivery.orderId, orderId, `${language}: the order id the receiver read back`);
      log(`${language}: settled, read back and delivered (order ${orderId})`);
    }

    await api("DELETE", `/api/v1/stores/${store.id}/webhooks/${webhook.id}`);
    receiver.child.kill();
    log(`${language}: all checks passed`);
  }
} finally {
  for (const receiver of receivers) receiver.child.kill();
}
log(`the samples passed: ${languages.join(", ")}`);
