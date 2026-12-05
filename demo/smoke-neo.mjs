// Checks neo-n3.mjs without a network: keys, public keys, addresses and WIFs published in neo-go's own tests
// (internal/keytestcases/testcases.go), the push of numbers, the transfer script's layout, and that a transaction
// signs and verifies. Run with `npm run smoke-neo`; it needs nothing installed. (neon-js's testKeys.json gives an
// older address for the first key: it was written for a Neo N3 preview, whose account script ended in
// Neo.Crypto.VerifyWithECDsaSecp256r1; the released N3 ends it in System.Crypto.CheckSig.)
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import {
  account, addressOf, base58Decode, base58Encode, fromUnits, GAS, parsePrivateKey, pushInt, scriptHashOfAddress, shownHash,
  signedTransaction, signTransaction, TESTNET_MAGIC, toUnits, toWif, transactionId, transferScript, unsignedTransaction,
} from "./neo-n3.mjs";

// neo-go's WIFs are kept as their SHA-256, so that no key-shaped string sits in this repository.
const vectors = [
  {
    address: "NPTmAHDxo6Pkyic8Nvu3kwyXoYJCvcCB6i",
    privateKey: "7d128a6d096f0c14c3a25a2b0c41cf79661bfcb4a8cc95aaaea28bde4d732344",
    publicKey: "02028a99826edc0c97d18e22b6932373d908d323aa7f92656a77ec26e8861699ef",
    wifSha256: "615bbf7aad87a012015b90584eefee6b8a202c52b9327c592bff27ec72d94e67",
  },
  {
    address: "NMBfzaEq2c5zodiNbLPoohVENARMbJim1r",
    privateKey: "9ab7e154840daca3a2efadaf0df93cd3a5b51768c632f5433f86909d9b994a69",
    publicKey: "031d8e1630ce640966967bc6d95223d21f44304133003140c3b52004dc981349c9",
    wifSha256: "e294336500a569380f58c1ab8f5acdf1cb9a0018c8a1e335ade9e3975c205b87",
  },
];
const sha256Hex = (text) => createHash("sha256").update(text).digest("hex");
for (const vector of vectors) {
  const key = account(vector.privateKey);
  assert.equal(key.publicKey.toString("hex"), vector.publicKey, "public key");
  assert.equal(key.address, vector.address, "address");
  const wif = toWif(key.privateKey);
  assert.equal(sha256Hex(wif), vector.wifSha256, "WIF");
  assert.deepEqual(parsePrivateKey(wif), key.privateKey, "WIF back to the key");
  assert.equal(account(wif).address, vector.address, "an account from the WIF");
}
const published = vectors[0];
const a = account(published.privateKey);
assert.deepEqual(scriptHashOfAddress(published.address), a.scriptHash, "address back to the script hash");
assert.equal(addressOf(scriptHashOfAddress(published.address)), published.address, "round trip");
assert.throws(() => scriptHashOfAddress(published.address.slice(0, -1) + "Z"), /checksum/, "a changed letter fails the checksum");
assert.deepEqual(base58Decode(base58Encode(Buffer.from([0, 0, 1, 2]))), Buffer.from([0, 0, 1, 2]), "leading zero bytes survive base58");

// Numbers as NeoVM pushes them.
assert.equal(pushInt(0).toString("hex"), "10");
assert.equal(pushInt(16).toString("hex"), "20");
assert.equal(pushInt(17).toString("hex"), "0011");
assert.equal(pushInt(128).toString("hex"), "01" + "8000", "128 needs a sign byte, so two bytes");
assert.equal(pushInt(10_000_000).toString("hex"), "02" + "80969800", "0.1 GAS");
assert.equal(pushInt(2n ** 31n).toString("hex"), "03" + "0000008000000000", "a sign byte pushes it to eight bytes");

assert.equal(toUnits("0.1", 8), 10_000_000n);
assert.equal(toUnits("1", 0), 1n);
assert.throws(() => toUnits("1.5", 0), /decimals/);
assert.equal(fromUnits(123_456_789n, 8), "1.23456789");
assert.equal(fromUnits(1n, 0), "1");

// The transfer script: null, amount, to, from, PUSH4 PACK, PUSH15, "transfer", the contract, System.Contract.Call, ASSERT.
const to = scriptHashOfAddress(published.address);
const script = transferScript(GAS.hash, a.scriptHash, to, 10_000_000n);
const expected = "0b" + "0280969800" + "0c14" + to.toString("hex") + "0c14" + a.scriptHash.toString("hex") + "14c0" + "1f"
  + "0c087472616e73666572" + "0c14" + "cf76e28bd0062c4a478ee35561011319f3cfa4d2" + "41627d5b52" + "39";
assert.equal(script.toString("hex"), expected, "transfer script");
assert.equal(shownHash(Buffer.from("cf76e28bd0062c4a478ee35561011319f3cfa4d2", "hex")), GAS.hash, "GAS in wire order");

// A transaction: header 25 bytes, one signer with CalledByEntry, no attribute, the script; it signs and verifies.
const unsigned = unsignedTransaction({ nonce: 1, systemFee: 997_7780, networkFee: 122_0520, validUntilBlock: 100, signer: a.scriptHash, script });
assert.equal(unsigned.length, 25 + 1 + 20 + 1 + 1 + 1 + script.length);
assert.equal(unsigned[0], 0, "version 0");
assert.equal(unsigned.readUInt32LE(1), 1, "nonce");
assert.equal(unsigned[25], 1, "one signer");
assert.equal(unsigned[46], 0x01, "scope CalledByEntry");
assert.match(transactionId(unsigned), /^0x[0-9a-f]{64}$/);
const signature = signTransaction(unsigned, TESTNET_MAGIC, a.privateKey, a.publicKey);
assert.equal(signature.length, 64);
const signed = signedTransaction(unsigned, signature, a.script);
assert.equal(signed.length, unsigned.length + 1 + 1 + 66 + 1 + 40);

console.log("smoke-neo: all checks passed");
