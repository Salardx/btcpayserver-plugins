// Neo N3 for the demo scripts, with Node's own crypto and nothing else: keys and addresses, a NEP-17 transfer
// script, transaction bytes and the witness of a standard (single-key) account. pay-neo.mjs uses it to pay an invoice
// on the testnet, smoke-neo.mjs checks it against a published key and address without a network.
import { createECDH, createHash, createPrivateKey, createPublicKey, sign, verify } from "node:crypto";

const sha256 = (bytes) => createHash("sha256").update(bytes).digest();
const ripemd160 = (bytes) => createHash("ripemd160").update(bytes).digest();

/** GAS and NEO are native contracts with the same hash on every Neo N3 network (as shown, big-endian). */
export const GAS = { hash: "0xd2a4cff31913016155e38e474a2c06d08be276cf", decimals: 8, symbol: "GAS" };
export const NEO = { hash: "0xef4073a0f2b305a38ec4050e4d3d28bc40ea63f5", decimals: 0, symbol: "NEO" };
/** The network magic of Neo N3 mainnet and of its public testnet (protocol.network in getversion). */
export const MAINNET_MAGIC = 860833102;
export const TESTNET_MAGIC = 894710606;

const ALPHABET = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";

export function base58Encode(bytes) {
  let number = BigInt("0x" + (Buffer.from(bytes).toString("hex") || "0"));
  let text = "";
  while (number > 0n) {
    text = ALPHABET[Number(number % 58n)] + text;
    number /= 58n;
  }
  for (const byte of bytes) {
    if (byte !== 0) break;
    text = "1" + text;
  }
  return text;
}

export function base58Decode(text) {
  let number = 0n;
  for (const char of text) {
    const digit = ALPHABET.indexOf(char);
    if (digit < 0) throw new Error("not base58"); // the text may be a key: never echo it
    number = number * 58n + BigInt(digit);
  }
  let hex = number.toString(16);
  if (hex.length % 2) hex = "0" + hex;
  const leading = text.length - text.replace(/^1+/, "").length;
  return Buffer.concat([Buffer.alloc(leading), number === 0n ? Buffer.alloc(0) : Buffer.from(hex, "hex")]);
}

const checksum = (payload) => sha256(sha256(payload)).subarray(0, 4);
const base58CheckEncode = (payload) => base58Encode(Buffer.concat([payload, checksum(payload)]));
function base58CheckDecode(text) {
  const bytes = base58Decode(text);
  const payload = bytes.subarray(0, bytes.length - 4);
  if (bytes.length < 5 || !checksum(payload).equals(bytes.subarray(bytes.length - 4))) throw new Error("bad checksum");
  return payload;
}

/** A private key from 32 bytes, from 64 hex digits (with or without 0x) or from a WIF. */
export function parsePrivateKey(value) {
  if (value instanceof Uint8Array) {
    if (value.length !== 32) throw new Error("a private key has 32 bytes");
    return Buffer.from(value);
  }
  const text = String(value ?? "").trim();
  if (/^(0x)?[0-9a-fA-F]{64}$/.test(text)) return Buffer.from(text.replace(/^0x/, ""), "hex");
  const payload = base58CheckDecode(text);
  if (payload.length !== 34 || payload[0] !== 0x80 || payload[33] !== 0x01) throw new Error("not a compressed-key WIF");
  return Buffer.from(payload.subarray(1, 33));
}

export const toWif = (privateKey) => base58CheckEncode(Buffer.concat([Buffer.from([0x80]), privateKey, Buffer.from([0x01])]));

/** The compressed public key (33 bytes) of a private key on secp256r1. */
export function publicKeyOf(privateKey) {
  const ecdh = createECDH("prime256v1");
  ecdh.setPrivateKey(privateKey);
  return ecdh.getPublicKey(null, "compressed");
}

/** PUSHDATA1 33 bytes of public key, then SYSCALL System.Crypto.CheckSig: the script of a standard account. */
export const verificationScript = (publicKey) => Buffer.concat([Buffer.from([0x0c, 0x21]), publicKey, Buffer.from("4156e7b327", "hex")]);
/** A script's hash (UInt160) in its byte order on the wire. */
export const scriptHashOf = (script) => ripemd160(sha256(script));
export const addressOf = (scriptHash) => base58CheckEncode(Buffer.concat([Buffer.from([0x35]), scriptHash]));

/** The script hash (wire order) of a Neo N3 address; throws on anything else. */
export function scriptHashOfAddress(address) {
  const payload = base58CheckDecode(String(address ?? ""));
  if (payload.length !== 21 || payload[0] !== 0x35) throw new Error(`not a Neo N3 address: ${address}`);
  return Buffer.from(payload.subarray(1));
}

/** A UInt160 as RPC shows it: 0x and big-endian hex. */
export const shownHash = (wireBytes) => "0x" + Buffer.from(wireBytes).reverse().toString("hex");
const wireHash = (shown) => Buffer.from(shown.replace(/^0x/, ""), "hex").reverse();

export function account(privateKeyValue) {
  const privateKey = parsePrivateKey(privateKeyValue);
  const publicKey = publicKeyOf(privateKey);
  const script = verificationScript(publicKey);
  const scriptHash = scriptHashOf(script);
  return { privateKey, publicKey, script, scriptHash, address: addressOf(scriptHash) };
}

// ---- scripts and transactions ----

function varInt(value) {
  if (value < 0xfd) return Buffer.from([value]);
  if (value <= 0xffff) return Buffer.from([0xfd, value & 0xff, value >> 8]);
  const b = Buffer.alloc(5);
  b[0] = 0xfe;
  b.writeUInt32LE(value, 1);
  return b;
}
const varBytes = (bytes) => Buffer.concat([varInt(bytes.length), bytes]);

function pushData(bytes) {
  if (bytes.length > 0xff) throw new Error("push longer than PUSHDATA1 holds");
  return Buffer.concat([Buffer.from([0x0c, bytes.length]), bytes]);
}

/** PUSH0..PUSH16 for small numbers, otherwise PUSHINT8..PUSHINT256 with the little-endian two's complement. */
export function pushInt(value) {
  const n = BigInt(value);
  if (n >= -1n && n <= 16n) return Buffer.from([0x10 + Number(n)]);
  let hex = (n < 0n ? -n : n).toString(16);
  if (hex.length % 2) hex = "0" + hex;
  let bytes = Buffer.from(hex, "hex").reverse();
  if (n < 0n) throw new Error("negative amounts are not needed here");
  if (bytes[bytes.length - 1] & 0x80) bytes = Buffer.concat([bytes, Buffer.from([0])]);
  const sizes = [1, 2, 4, 8, 16, 32];
  const size = sizes.find((s) => s >= bytes.length);
  if (size === undefined) throw new Error("number too large");
  return Buffer.concat([Buffer.from([sizes.indexOf(size)]), bytes, Buffer.alloc(size - bytes.length)]);
}

/**
 * `transfer(from, to, amount, null)` on a NEP-17 contract, the way neo-cli builds it: the arguments packed into an
 * array (pushed last to first), CallFlags.All, the method, the contract, SYSCALL System.Contract.Call, then ASSERT, so
 * a transfer that returns false fails the whole transaction instead of passing as a success.
 */
export function transferScript(tokenHash, fromScriptHash, toScriptHash, units) {
  return Buffer.concat([
    Buffer.from([0x0b]), // PUSHNULL: data
    pushInt(units),
    pushData(toScriptHash),
    pushData(fromScriptHash),
    Buffer.from([0x14, 0xc0]), // PUSH4, PACK
    Buffer.from([0x1f]), // PUSH15: CallFlags.All
    pushData(Buffer.from("transfer")),
    pushData(wireHash(tokenHash)),
    Buffer.from("41627d5b52", "hex"), // SYSCALL System.Contract.Call
    Buffer.from([0x39]), // ASSERT
  ]);
}

/** The bytes a transaction is hashed over: everything but its witnesses. One signer, scope CalledByEntry. */
export function unsignedTransaction({ nonce, systemFee, networkFee, validUntilBlock, signer, script }) {
  const header = Buffer.alloc(25);
  header[0] = 0; // version
  header.writeUInt32LE(nonce >>> 0, 1);
  header.writeBigInt64LE(BigInt(systemFee), 5);
  header.writeBigInt64LE(BigInt(networkFee), 13);
  header.writeUInt32LE(validUntilBlock >>> 0, 21);
  return Buffer.concat([header, varInt(1), signer, Buffer.from([0x01]), varInt(0), varBytes(script)]);
}

/** A transaction's id as RPC shows it: the reversed SHA-256 of its unsigned bytes. */
export const transactionId = (unsigned) => "0x" + Buffer.from(sha256(unsigned)).reverse().toString("hex");

/** The signature of a standard account: secp256r1 over SHA-256 of the network magic (LE) and the transaction hash. */
export function signTransaction(unsigned, magic, privateKey, publicKey) {
  const signData = Buffer.alloc(36);
  signData.writeUInt32LE(magic >>> 0, 0);
  sha256(unsigned).copy(signData, 4);
  const key = privateKeyObject(privateKey, publicKey);
  const signature = sign("sha256", signData, { key, dsaEncoding: "ieee-p1363" });
  if (!verify("sha256", signData, { key: createPublicKey(key), dsaEncoding: "ieee-p1363" }, signature))
    throw new Error("the signature does not verify");
  return signature;
}

/** The whole transaction with one witness: invocation `PUSHDATA1 <signature>`, verification the account's script. */
export function signedTransaction(unsigned, signature, verification) {
  return Buffer.concat([unsigned, varInt(1), varBytes(pushData(signature)), varBytes(verification)]);
}

function privateKeyObject(privateKey, publicKey) {
  const ecdh = createECDH("prime256v1");
  ecdh.setPrivateKey(privateKey);
  const point = ecdh.getPublicKey(null, "uncompressed");
  if (!Buffer.from(publicKey).equals(ecdh.getPublicKey(null, "compressed"))) throw new Error("the public key is not this key's");
  const b64url = (bytes) => Buffer.from(bytes).toString("base64url");
  return createPrivateKey({ format: "jwk", key: { kty: "EC", crv: "P-256", d: b64url(privateKey), x: b64url(point.subarray(1, 33)), y: b64url(point.subarray(33)) } });
}

export function toUnits(amount, decimals) {
  const [whole, fraction = ""] = String(amount).split(".");
  if (!/^\d+$/.test(whole) || !/^\d*$/.test(fraction)) throw new Error(`not an amount: ${amount}`);
  if (fraction.length > decimals) throw new Error(`more than ${decimals} decimals`);
  return BigInt(whole + fraction.padEnd(decimals, "0"));
}

export function fromUnits(units, decimals) {
  const digits = BigInt(units).toString().padStart(decimals + 1, "0");
  const fraction = decimals ? digits.slice(digits.length - decimals).replace(/0+$/, "") : "";
  return digits.slice(0, digits.length - decimals) + (fraction ? "." + fraction : "");
}
