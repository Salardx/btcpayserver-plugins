// Pays a BTCPay invoice on the Neo N3 testnet the way a customer's wallet would, from a throwaway account:
//
//   node pay-neo.mjs --to N<address> --amount 0.1                  GAS (the default)
//   node pay-neo.mjs --to N<address> --amount 1 --asset NEO         NEO, whole units only
//   node pay-neo.mjs --show balances                                what the payer holds, without paying
//   add --dry-run true to build, price and sign the transfer without sending it
//
// The payer comes from the environment: NEO_PAYER_KEY (a WIF, or 64 hex digits; a testnet key). Never commit it.
// Optional: NEO_RPC (a JSON-RPC URL of a Neo N3 testnet node; default https://testnet1.neo.coz.io:443).
// The node must report the testnet's network magic, so the script cannot pay on mainnet: it is for demos.
// The transfer is a NEP-17 `transfer` with an ASSERT after it, priced by the node (invokescript for the system fee,
// calculatenetworkfee for the network fee), signed with neo-n3.mjs and sent with sendrawtransaction.
// Prints one JSON line, { hash, height, receiver, amount, token, status }, for the recorder that called it.
import { randomInt } from "node:crypto";
import {
  account, fromUnits, GAS, MAINNET_MAGIC, NEO, scriptHashOfAddress, shownHash, signedTransaction, signTransaction, TESTNET_MAGIC,
  toUnits, transactionId, transferScript, unsignedTransaction,
} from "./neo-n3.mjs";

const args = {};
for (let i = 2; i < process.argv.length; i += 2)
  if (process.argv[i].startsWith("--"))
    args[process.argv[i].slice(2)] = process.argv[i + 1];
const nodeUrl = process.env.NEO_RPC ?? "https://testnet1.neo.coz.io:443";
const showBalances = args.show === "balances";
const dryRun = args["dry-run"] === "true";
const asset = String(args.asset ?? "GAS").toUpperCase();
const token = asset === "NEO" ? NEO : asset === "GAS" ? GAS : null;

let payer;
try {
  payer = account(process.env.NEO_PAYER_KEY);
} catch {
  payer = null;
}
if (!payer || !token || (!showBalances && (!args.to || !args.amount))) {
  console.error("usage: NEO_PAYER_KEY=<WIF> [NEO_RPC=https://...] node pay-neo.mjs --to <N3 address> --amount <decimal> [--asset GAS|NEO] [--dry-run true] | --show balances");
  process.exit(2);
}

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

// A public node that throttles is asked again after a moment; any other refusal is final.
async function rpc(method, params) {
  for (let attempt = 1; ; attempt++) {
    const response = await fetch(nodeUrl, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ jsonrpc: "2.0", id: 1, method, params }),
    });
    const json = (await response.json().catch(() => null)) ?? { error: { code: response.status, message: `HTTP ${response.status}` } };
    if (!json.error) return json.result;
    const throttled = response.status === 429 || /rate limit|too many requests/i.test(String(json.error.message));
    if (!throttled || attempt === 6) throw new Error(`${method}: ${JSON.stringify(json.error)}`);
    await sleep(1500 * attempt);
  }
}

const magic = (await rpc("getversion", [])).protocol?.network;
if (magic !== TESTNET_MAGIC)
  throw new Error(`the node reports network ${magic}, not the Neo N3 testnet (${TESTNET_MAGIC})${magic === MAINNET_MAGIC ? "; it is mainnet, and this script pays on the testnet only" : ""}`);

async function balanceOf(contract) {
  const result = await rpc("invokefunction", [contract.hash, "balanceOf", [{ type: "Hash160", value: shownHash(payer.scriptHash) }]]);
  if (result.state !== "HALT") throw new Error(`balanceOf on ${contract.symbol}: ${result.exception}`);
  return BigInt(result.stack[0].value);
}

/** Sends the payment and waits for its block; true when the transaction ran to the end (HALT). */
async function payInvoice() {
  const units = toUnits(args.amount, token.decimals);
  if (units <= 0n) throw new Error("the amount must be above zero");
  const to = scriptHashOfAddress(args.to);
  const held = await balanceOf(token);
  if (held < units && !dryRun) throw new Error(`the payer ${payer.address} holds ${fromUnits(held, token.decimals)} ${token.symbol}, the payment needs ${args.amount}`);

  const script = transferScript(token.hash, payer.scriptHash, to, units);
  const signers = [{ account: shownHash(payer.scriptHash), scopes: "CalledByEntry" }];
  const test = await rpc("invokescript", [script.toString("base64"), signers]);
  if (test.state !== "HALT" && !dryRun) throw new Error(`the transfer would fail on chain: ${test.exception}`);
  const systemFee = BigInt(test.gasconsumed);

  const validUntilBlock = (await rpc("getblockcount", [])) + 240; // about twelve minutes at a block every three seconds
  const nonce = randomInt(0, 0xffffffff);
  // The node prices the witness from a transaction that carries one; a placeholder signature has the same size.
  const draft = unsignedTransaction({ nonce, systemFee, networkFee: 0n, validUntilBlock, signer: payer.scriptHash, script });
  const networkFee = BigInt((await rpc("calculatenetworkfee", [signedTransaction(draft, Buffer.alloc(64), payer.script).toString("base64")])).networkfee);

  const gasHeld = token === GAS ? held : await balanceOf(GAS);
  const gasNeeded = systemFee + networkFee + (token === GAS ? units : 0n);
  if (gasHeld < gasNeeded && !dryRun) throw new Error(`the payer ${payer.address} holds ${fromUnits(gasHeld, 8)} GAS, the payment and its fees need ${fromUnits(gasNeeded, 8)}`);

  const unsigned = unsignedTransaction({ nonce, systemFee, networkFee, validUntilBlock, signer: payer.scriptHash, script });
  const raw = signedTransaction(unsigned, signTransaction(unsigned, magic, payer.privateKey, payer.publicKey), payer.script);
  const hash = transactionId(unsigned);
  if (dryRun) {
    console.log(JSON.stringify({
      dryRun: true, hash, payer: payer.address, receiver: args.to, amount: args.amount, token: token.symbol, testState: test.state,
      systemFee: fromUnits(systemFee, 8), networkFee: fromUnits(networkFee, 8), bytes: raw.length,
    }));
    return true;
  }

  const sent = await rpc("sendrawtransaction", [raw.toString("base64")]);
  if (sent.hash !== hash) throw new Error(`the node accepted ${sent.hash}, but this transaction is ${hash}`);
  let log = null;
  for (let attempt = 0; attempt < 90 && !log; attempt++) {
    await sleep(1000);
    log = await rpc("getapplicationlog", [hash]).catch(() => null);
  }
  if (!log) throw new Error(`${hash} is not in a block after 90 seconds`);
  const ok = log.executions?.[0]?.vmstate === "HALT";
  console.log(JSON.stringify({
    hash,
    height: await rpc("gettransactionheight", [hash]),
    receiver: args.to,
    amount: args.amount,
    token: token.symbol,
    status: ok ? "success" : "fault",
  }));
  return ok;
}

// Exit codes are set, not forced: the process ends by itself once its connections are closed.
if (showBalances) {
  console.log(JSON.stringify({ payer: payer.address, gas: fromUnits(await balanceOf(GAS), 8), neo: fromUnits(await balanceOf(NEO), 0) }));
} else {
  process.exitCode = (await payInvoice()) ? 0 : 1;
}
