#!/usr/bin/env node
// Neo payments through BTCPay Server's Greenfield API, in JavaScript (Node 18 or later, no package): create an invoice
// in GAS or NEO, learn that it is paid (by asking, or from the store's webhook), and read the payment back.
//
// Settings, from the environment:
//   BTCPAY_URL              the server, for example https://btcpay.example.com
//   BTCPAY_API_KEY          an API key that may create and view the store's invoices
//   BTCPAY_STORE_ID         the store
//   BTCPAY_WEBHOOK_SECRET   listen only: the secret of the store's webhook that points here
//
// Commands; each prints one JSON object per line:
//   node neo-payments.mjs create <amount> <currency> [payment method] [order id]
//       An invoice that offers one payment method: GAS-NEO by default, NEO-NEO when the currency is NEO.
//   node neo-payments.mjs wait <invoice id> [seconds]
//       Asks every three seconds until the invoice is settled, expired or invalid (600 seconds at most by default),
//       then lists its payments. Exits with 0 when it is settled.
//   node neo-payments.mjs listen <port>
//       Receives the store's webhooks on http://127.0.0.1:<port>/, checks each signature, and on InvoiceSettled asks
//       the API for the invoice before the order would be fulfilled.
//
// The whole flow is in ../README.md.
import { createHmac, timingSafeEqual } from "node:crypto";
import { createServer } from "node:http";

function setting(name) {
  const value = process.env[name];
  if (!value) throw new Error(`Set ${name}.`);
  return value;
}

async function greenfield(method, path, body) {
  const url = `${setting("BTCPAY_URL").replace(/\/+$/, "")}/api/v1/stores/${encodeURIComponent(setting("BTCPAY_STORE_ID"))}${path}`;
  const response = await fetch(url, {
    method,
    headers: { Authorization: `token ${setting("BTCPAY_API_KEY")}`, "Content-Type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body),
    signal: AbortSignal.timeout(30_000),
  });
  const text = await response.text();
  if (!response.ok) throw new Error(`${method} ${path}: HTTP ${response.status} ${text}`);
  return text ? JSON.parse(text) : null;
}

const print = (value) => console.log(JSON.stringify(value));
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const defaultMethod = (currency) => (currency.toUpperCase() === "NEO" ? "NEO-NEO" : "GAS-NEO");

async function create(amount, currency, paymentMethod = defaultMethod(currency), orderId = `order-${Date.now()}`) {
  // One payment method on the invoice. lazyPaymentMethods false makes BTCPay Server give the invoice its Neo address
  // now, so the address and the amount can be read back at once.
  const invoice = await greenfield("POST", "/invoices", {
    amount,
    currency,
    metadata: { orderId },
    checkout: { paymentMethods: [paymentMethod], lazyPaymentMethods: false, expirationMinutes: 30 },
  });
  const methods = await greenfield("GET", `/invoices/${encodeURIComponent(invoice.id)}/payment-methods`);
  const prompt = methods.find((method) => method.paymentMethodId === paymentMethod);
  if (!prompt) {
    throw new Error(`Invoice ${invoice.id} came without ${paymentMethod}: every address of the payment method may be held by an open invoice or rest after a payment. Add addresses to it.`);
  }
  // What a shop shows instead of redirecting to checkoutLink: the address, the amount and the payment link (a QR code).
  print({
    invoiceId: invoice.id,
    checkoutLink: invoice.checkoutLink,
    paymentMethodId: paymentMethod,
    destination: prompt.destination,
    amount: prompt.due,
    paymentLink: prompt.paymentLink,
  });
  return 0;
}

async function wait(invoiceId, seconds = 600) {
  const path = `/invoices/${encodeURIComponent(invoiceId)}`;
  const deadline = Date.now() + seconds * 1000;
  let status;
  for (;;) {
    // New until the transfer is found. Neo blocks are final, so a payment in full settles the invoice at once.
    ({ status } = await greenfield("GET", path));
    if (["Settled", "Expired", "Invalid"].includes(status) || Date.now() >= deadline) break;
    await sleep(3000);
  }
  const payments = [];
  for (const method of await greenfield("GET", `${path}/payment-methods`)) {
    for (const payment of method.payments ?? []) {
      // A Neo payment's id is "<transaction hash>-<index of the transfer in it>-<payment method>"; the index can be -1.
      payments.push({
        paymentMethodId: method.paymentMethodId,
        transaction: payment.id.split("-")[0],
        value: payment.value,
        status: payment.status,
      });
    }
  }
  print({ invoiceId, status, payments });
  return status === "Settled" ? 0 : 1;
}

/** BTCPay Server signs each delivery: "BTCPay-Sig: sha256=<HMAC-SHA256 of the body with the webhook's secret, in hex>". */
function signatureMatches(body, header, secret) {
  const prefix = "sha256=";
  if (typeof header !== "string" || !header.startsWith(prefix)) return false;
  const signature = Buffer.from(header.slice(prefix.length), "hex");
  const expected = createHmac("sha256", secret).update(body).digest();
  return signature.length === expected.length && timingSafeEqual(signature, expected);
}

function listen(port) {
  const secret = setting("BTCPAY_WEBHOOK_SECRET");
  const server = createServer(async (request, response) => {
    if (request.method !== "POST") {
      response.writeHead(405).end();
      return;
    }
    try {
      // The signature covers the raw body: check it before parsing.
      const chunks = [];
      for await (const chunk of request) chunks.push(chunk);
      const body = Buffer.concat(chunks);
      if (!signatureMatches(body, request.headers["btcpay-sig"], secret)) {
        print({ signature: "invalid" });
        response.writeHead(401).end();
        return;
      }
      const { type, invoiceId, deliveryId } = JSON.parse(body.toString("utf8"));
      if (type === "InvoiceSettled" && invoiceId) {
        // The message says the invoice is settled; the API confirms it before the order is fulfilled. Fulfil each
        // order once: a message can come twice.
        const invoice = await greenfield("GET", `/invoices/${encodeURIComponent(invoiceId)}`);
        print({ event: type, invoiceId, deliveryId, signature: "valid", invoiceStatus: invoice.status, orderId: invoice.metadata?.orderId });
      } else {
        print({ event: type, invoiceId, deliveryId, signature: "valid" });
      }
      response.writeHead(200).end();
    } catch (error) {
      // A 5xx answer asks BTCPay Server to deliver the message again later (if the webhook's automatic redelivery is on).
      console.error(error.message ?? String(error));
      if (!response.headersSent) response.writeHead(500);
      response.end();
    }
  });
  return new Promise((resolve, reject) => {
    // A port that is taken ends the command with its error, as in the other samples.
    server.on("error", reject);
    server.on("close", () => resolve(0));
    server.listen(port, "127.0.0.1", () => print({ listening: `http://127.0.0.1:${port}/` }));
  });
}

const [command, ...rest] = process.argv.slice(2);
// Seconds and ports are whole numbers (a port from 1 to 65535); anything else is a usage error.
const whole = (text) => (/^\d+$/.test(text) ? Number(text) : undefined);
const portNumber = (text) => (whole(text) >= 1 && whole(text) <= 65535 ? whole(text) : undefined);
try {
  if (command === "create" && rest.length >= 2) process.exitCode = await create(...rest);
  else if (command === "wait" && rest.length === 1) process.exitCode = await wait(rest[0]);
  else if (command === "wait" && rest.length === 2 && whole(rest[1]) !== undefined) process.exitCode = await wait(rest[0], whole(rest[1]));
  else if (command === "listen" && rest.length === 1 && portNumber(rest[0]) !== undefined) process.exitCode = await listen(portNumber(rest[0]));
  else {
    console.error([
      "usage: node neo-payments.mjs create <amount> <currency> [payment method] [order id]",
      "       node neo-payments.mjs wait <invoice id> [seconds]",
      "       node neo-payments.mjs listen <port>",
    ].join("\n"));
    process.exitCode = 2;
  }
} catch (error) {
  console.error(error.message ?? String(error));
  process.exitCode = 1;
}
