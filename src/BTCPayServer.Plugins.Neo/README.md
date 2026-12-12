# Neo Payment Watcher for BTCPay Server

Accept GAS, NEO, bNEO and NEP-17 tokens on Neo N3, and GAS and ERC-20 tokens on Neo X, in a [BTCPay Server](https://btcpayserver.org) store. Payments go straight to addresses you control. The plugin only watches the chain: there is no node to run, no key on the server and nobody holding your money in between.

This page is for the merchant or administrator who sets the plugin up. How it works inside is in the [repository README](../../README.md).

**Status: 0.2.1, released on the BTCPay plugin builder and not yet listed in BTCPay Server's plugin directory.** It needs BTCPay Server 2.4.7 or later. On every change, CI takes invoices from creation to settlement inside a real BTCPay Server against test nodes. The plugin has not yet carried a merchant's traffic, so start with small amounts. To try it in about fifteen minutes, for example before reviewing it, see [Testing the Neo plugin](TESTING.md).

## What you need

- A BTCPay Server, version 2.4.7 or later, where you are a server administrator. Installing a plugin is a server administrator's right.
- A wallet whose keys only you hold, and several receiving addresses from it: a Neo N3 wallet for Neo N3, an Ethereum-style wallet for Neo X. [How many addresses](#how-many-addresses) says how many.
- Nothing else. The plugin reads public Neo nodes; you can point it at a node of your own.

## Payment methods

| Name in BTCPay Server | Chain | What the customer sends | Payment method id |
| --- | --- | --- | --- |
| GAS on Neo N3 | Neo N3 | GAS, the exact amount | `GAS-NEO` |
| NEO on Neo N3 | Neo N3 | whole NEO, rounded up | `NEO-NEO` |
| bNEO on Neo N3 | Neo N3 | bNEO, the exact amount | `BNEO-NEO` |
| GAS on Neo X | Neo X | GAS, the exact amount | `GAS-NEOX` |
| a token you name | Neo N3 or Neo X | a NEP-17 or ERC-20 token | `CODE-NEO` or `CODE-NEOX` |

BTCPay Server's own network setting picks the networks. A mainnet server uses Neo N3 mainnet and Neo X mainnet. A testnet or regtest server uses the Neo N3 testnet (network 894710606) and the Neo X testnet (chain 12227332), and every name ends in "(testnet)". bNEO has no testnet contract built in; see [More tokens](#more-tokens).

## Install

Until the plugin is listed in BTCPay Server's plugin directory, install it from its package:

1. Open the plugin's page on the BTCPay plugin builder, https://plugin-builder.btcpayserver.org/public/plugins/neo-payments, and press **Download**. You get the file `BTCPayServer.Plugins.Neo.btcpay`.
2. In BTCPay Server open the **Plugins** menu at the top right and choose **Installed Plugins**. Press **Upload Plugin**, choose the file and press **Upload**.
3. Restart BTCPay Server. The page says that a restart is needed and offers **Restart now**.

After the restart, "Neo Payment Watcher" is among the installed plugins, every store has **Neo** under **Wallets**, and the **Server Settings** menu at the top right has **Neo N3** and **Neo X**.

To build the package from source instead, see [Install](../../README.md#install) in the repository README.

## Set up a store

1. In the store, open **Wallets → Neo**. The payment methods appear under it. Open the one you want, for example **GAS on Neo N3**.
2. Paste one or more of your addresses into the field and press **Add address(es)**. Several can be separated by commas or new lines.
   - A Neo N3 address starts with `N`. Its checksum is verified before it is accepted, so a typing error is refused.
   - A Neo X address is `0x` followed by 40 hex digits. Paste it as your wallet shows it, in mixed case: its checksum is then verified. An address written all in lower case, or all in upper case, carries no checksum and is accepted as typed, so compare it with your wallet.
3. Check that **Enabled** is switched on, choose the **Payment link format** (see [below](#payment-link-format)) and press **Save**.
4. Read the status line on the page. "Node connected. Last block scanned: …, chain tip: …" means the chain is being read. Reading starts within a minute of the first address.
5. Create an invoice for a small amount, pay it from another wallet, and watch it become settled.

Repeat this for each currency you want to accept. The same Neo N3 addresses can be listed under GAS, NEO, bNEO and your tokens: an address that an invoice holds is held for all currencies of the chain, and an invoice that offers several of them shows one address for all of them when they list the same addresses. Neo X addresses are a different kind and go under **GAS on Neo X**.

## How many addresses

The plugin knows who paid by where the money arrived. So every invoice that can still be paid holds one of your addresses for itself, and the customer has nothing to type besides the amount.

- An invoice paid in full before it expires keeps its address for fifteen minutes after its last payment and then gives it back. In that time a second transfer the same customer sends by mistake cannot become the payment of somebody else's invoice.
- An invoice you mark as settled or invalid gives its address back at once, unless it received a payment in the last fifteen minutes.
- Any other invoice keeps its address until BTCPay Server stops watching it, and fifteen minutes longer. BTCPay Server watches an invoice until it expires (15 minutes by default) and then for the time in the store's **Settings**, section **Payment**, under "Payment invalid if transactions fails to confirm … after invoice expiration". That time is 1,440 minutes, one day, by default.

With these defaults an unpaid invoice holds an address for about a day and half an hour, whether or not anyone opened its checkout, and a paid one for a quarter of an hour after it was paid. A store with a single address can therefore take one invoice at a time, and after a paid one the next no sooner than a quarter of an hour later. List more addresses than the invoices your store creates in its busiest 24 hours. Addresses you do not use cost nothing.

You need fewer addresses if you shorten that setting; ten minutes is its minimum. It applies to every payment method of the store. It is the same time that lets a Bitcoin payment confirm, so think twice before shortening it in a store that also takes Bitcoin.

When no address is free, a new invoice is created without that payment method, and the **Events** on the invoice's page say: "GAS-NEO: Payment method unavailable (Every GAS on Neo N3 address of this store is held by an open invoice or rests after a payment. Add addresses, or wait for one to free up.)". If it was the invoice's only payment method, BTCPay Server refuses the invoice with "Error retrieving a matching payment method or rate.". The table on the payment method's page shows which addresses are free and which are reserved right now.

Where the addresses come from:

- **Neo N3.** Any wallet that gives you more than one address will do. For many at once, Neo's own command-line wallet has `create address 100`, which creates a hundred addresses and writes them to `address.txt`.
- **Neo X.** Any Ethereum-style wallet; each account is an address.

The plugin never asks for a key. Keep the keys of these addresses as safe as the money they receive.

## Payment link format

The QR code on the checkout holds either a payment link or the bare address:

- **NEP-9 link** on Neo N3, **EIP-681 link** on Neo X. A wallet that understands the link fills in the address and the amount. On Neo N3 the link looks like `neo:N…?asset=gas&amount=1.5`; on Neo X like `ethereum:0x…@47763?value=1500000000000000000`.
- **Address only.** Every wallet can scan it, and the customer types the amount.

Try your checkout with the wallets your customers use. If they do not read the link, choose **Address only**.

## When a customer pays

1. The checkout is BTCPay Server's usual one: the amount, the address and the QR code.
2. The customer sends that amount to that address from their wallet.
3. The plugin finds the transfer in the block that holds it. Neo N3 and Neo X blocks are final as soon as they exist, so an invoice paid in full is settled right away. There are no confirmations to wait for.
4. The invoice's page lists the payment under **Neo payments**: the method, the receiving address, the transaction with a link to the explorer (Dora for Neo N3, the Neo X explorer for Neo X), the block and the amount.

**Each invoice is paid once, to the address it shows.** Tell your customers so, because addresses are used again for later invoices:

- **Paid in part.** The invoice stays open until it expires, and a second transfer to the same address completes it.
- **Paid too much.** The surplus counts when the transfer finds the invoice still open. Once an invoice is settled, a further transfer to its address is not added to it.
- **Paid twice.** Once an invoice is settled, its address rests for fifteen minutes from the last payment: no other invoice takes it, and a second transfer sent by mistake is recorded nowhere. The money is at your address: return it to the customer yourself.
- **Paid late.** A payment that arrives after the invoice has expired, but while BTCPay Server still watches it (see [How many addresses](#how-many-addresses)) or in the fifteen minutes after, is recorded on the invoice. If it covers the amount, BTCPay Server keeps the invoice as expired and marks it as paid late; it does not settle it by itself.
- **Paid later than that.** The transfer no longer belongs to that invoice. If a newer invoice holds the address in that currency by then, the transfer is booked on the newer invoice, although another customer sent it. If no invoice holds the address, the transfer is not recorded at all. Either way the money is at your address, in your wallet: settle such a case with the customers yourself.

## NEO comes in whole units

NEO cannot be divided. An invoice asks for a whole number of NEO, rounded up: one worth 2.2 NEO asks for 3. The checkout shows that number before the customer pays, and BTCPay Server books the difference as rounding, not as an overpayment. The same rule of BTCPay Server has a side effect: while NEO is one of an invoice's currencies, a surplus paid in another currency is also booked as rounding when it is worth less than one NEO, so the invoice is not marked as paid over.

Enable GAS or bNEO next to NEO for customers who want to pay the exact amount.

## Prices

BTCPay Server prices each invoice with the store's rate rules. The plugin brings defaults:

- **GAS and NEO:** Binance's GAS/USDT and NEO/USDT prices, turned into dollars with Kraken's rate for USDT.
- **Any other currency** (euro, lira, yen): through bitcoin, which every store already prices in its own currency.
- **bNEO:** priced as NEO, one for one.

You can replace these under the store's **Settings → Rates**, as for any other currency. A store with **Advanced rate rule scripting** switched on there does not get these defaults: its script must price GAS and NEO. A script started after the plugin was installed begins as a copy of the defaults and has them. Binance does not answer servers in the United States; a store hosted there switches on **Advanced rate rule scripting** and puts another source in place of `binance` in the GAS and NEO lines. Choosing another source without scripting leaves these lines as they are, because they name their sources.

## More tokens

The server administrator can add any NEP-17 token on Neo N3, or any ERC-20 token on Neo X, as a payment method. One setting does it, read when BTCPay Server starts:

- The setting is `NEO_TOKENS` for Neo N3 and `NEOX_TOKENS` for Neo X. As environment variables they are `BTCPAY_NEO_TOKENS` and `BTCPAY_NEOX_TOKENS`.
- An entry is `CODE:contract:decimals`; several entries are separated by commas. Example: `BTCPAY_NEO_TOKENS=FLM:0xf0151f528127558851b39c2cd8aa47da7418ab28:8`.
- `CODE` becomes the currency code in BTCPay Server: 2 to 10 letters and digits, starting with a letter. It cannot be a currency BTCPay Server already knows, such as USD, EUR or BTC.
- A fourth part says how to price the token: `:USD` for a dollar token, `:NEO` for a wrapped NEO, `:BTC` for a wrapped bitcoin. Any currency BTCPay Server can already price works. Without it, the store's rate rules must price the code.
- The contract must answer `decimals` and `symbol`.
- Restart BTCPay Server after a change.

Before such a token takes its first invoice, the plugin reads the contract's decimals from the chain. If they differ from the setting, or the contract cannot be read, the token stays off and its page in the store says why: a wrong count would misread every payment by a power of ten. An entry that cannot be used (malformed, a currency BTCPay Server already has, or a code or contract used twice) is left out and named on the plugin's server page (**Server Settings → Neo N3** or **Neo X**). The table "Payment methods" there lists every payment method with its contract, its decimals and where it comes from.

The plugin checks a token's decimals, not what stands behind the token. Which tokens you trust is your decision, and no dollar token is built in.

On the Neo N3 testnet, `BTCPAY_NEO_BNEO_CONTRACT` names the bNEO contract to use. On mainnet NeoBurger's contract is built in.

## Your own node

By default the plugin reads two public nodes per chain. It moves to the other when a call to one fails, and also when one keeps answering but has stopped following its chain: its newest block has stayed the same for two minutes. To use a node of your own, open **Server Settings → Neo N3** (or **Neo X**), enter its **JSON-RPC URL** and save. The same can be set as `BTCPAY_NEO_JSONRPC_URI` or `BTCPAY_NEOX_JSONRPC_URI`; a URL saved on the page comes first. An empty field means the default: the public nodes, or the URL from that variable when it is set.

- A URL of your own replaces the public nodes. There is then no second node to fall back on.
- A Neo N3 node must answer `getapplicationlog`, which the ApplicationLogs plugin of neo-cli provides. That is where transfers are read.
- Enter a node of the right network: a mainnet node on a mainnet server. The plugin asks a node which network it is on before it reads it. While a node of another network is set, the store page shows "Node problem: …", new invoices leave Neo out, and nothing is read from that node: no payment is recorded and the plugin keeps its place in the chain. Once the URL is corrected, it goes on from where it stopped.
- Blocks are read only while an invoice can still be paid. With none open, the plugin only follows the number of the newest block and asks the node, once a minute, which network it is on.

## Keeping an eye on it

- The status line on each payment method's page shows the last block scanned and the chain's newest block, while the node answers and the plugin is in step with it.
- When a Neo node cannot be reached, server administrators see it in the box "Your nodes are syncing …" that BTCPay Server shows at the bottom right of its pages.
- While the node cannot be reached, is on another network, or stands more than about ten minutes of blocks away from the plugin's place in the chain, new invoices are created without the Neo payment methods. Their Events say "Payment method unavailable (The Neo N3 node is not available or the listener is behind.)".
- Invoices that are already open are not lost when the plugin catches up in time. It goes on from the block where it stopped, and a payment made in the meantime is recorded if BTCPay Server still watches its invoice by then. If the invoice expired first, it shows as paid late although the customer paid in time: check the transaction in the explorer and settle the invoice by hand.
- A node that answers but has stopped following its chain does not show in BTCPay Server's box, and invoices are still offered. The plugin notices it when the node's newest block has stayed the same for two minutes. With the built-in nodes it then moves to the other one. With a node of your own it can only say so in the server log ("… the node's newest block, …, has been the same for … minutes"); payments made meanwhile are read once the node follows its chain again, if BTCPay Server still watches their invoices by then.
- Keep the server's clock right to within five minutes. To tell an invoice's payment from an older transfer to the same address, the plugin asks two things of a transfer: its block must be newer than the newest block the server knew of when the invoice took its address, and by the block's time it must not be more than five minutes older than the invoice. On a server whose clock runs further ahead than that, a payment made right after the invoice was created is overlooked. The end of an invoice's payment window, the fifteen minutes an address rests and the check that a node is up to date compare the server's clock with times from the chain too.

## Security

**What the plugin cannot lose.** It holds no private key and no seed. Someone who takes over the server, or an administrator's account, cannot spend what you have received. The keys are in your wallet. (If a node URL you save on the server page carries an API key, that URL is kept in BTCPay Server's settings.)

**What to guard: the list of receiving addresses.** Whoever can change a store's settings could put an address of their own there, and later payments would go to them. So:

- Keep BTCPay Server up to date.
- Turn on two-factor login for every account that can change the store's or the server's settings, and give that right to as few people as you can. API keys that may change store settings deserve the same care.
- Look at the address list on each payment method's page from time to time and compare it with your wallet. Every address there must be yours.
- Check that money arrives where you expect it. Each payment on an invoice names the address that received it.

**What to guard: the node.** The plugin believes what its node reports, so a node that lies could make an unpaid invoice look paid. Only server administrators can change the node. The built-in nodes are reached over HTTPS. If you set a node of your own, use one you trust, over HTTPS unless it runs on the server itself.

**Two rules for the addresses.**

- Use them for this store only. Any transfer to an address that an open invoice holds, in a currency that invoice offers, counts toward it, whoever sent it. A top-up of your own would be booked as a customer's payment.
- Do not list the same address on two BTCPay Servers. Each would hand it out without knowing of the other.

**What does not count as a payment.** A failed transaction. A "Transfer" announced by a contract other than GAS, NEO, bNEO or a token you named. A transfer from an address to itself. A transfer from before the invoice took its address: one in a block the server knew of by then, or in a block more than five minutes older than the invoice. On Neo N3, newly created tokens, such as the GAS that the network pays to an address for the NEO it holds: nobody sent it, so it settles nothing. (On Neo X a token minted straight to your address does count.)

## Limits

- The plugin watches; it cannot send. Refunds and payouts are made from your own wallet.
- Addresses are used again, so a transfer to the address of an old invoice can end up on somebody else's invoice; see [When a customer pays](#when-a-customer-pays).
- On Neo X, GAS sent by a contract (a smart-contract wallet, some exchange withdrawals) is an internal transfer and is not detected. GAS sent from an ordinary wallet is. Tokens on Neo X, and every transfer on Neo N3, are found whoever sends them.
- NEO is paid in whole units, as described above.
- After a restart the plugin asks the chain again for the decimals of each token you named. If the node cannot answer when a payment in such a token arrives for an invoice from before the restart, the plugin tries for up to three minutes, holding back the chain's other payments meanwhile, and then leaves that one payment out, with an error in the server log that names the transaction. Settle that invoice by hand.

## When something is not right

| What you see | What it means | What to do |
| --- | --- | --- |
| "Add at least one Neo N3 address before enabling this payment method." | The payment method has no address yet. | Add one. |
| "Address 1 is not a valid Neo N3 address." | A typing error, or an address of the other chain. | Neo N3 addresses start with `N`; Neo X addresses start with `0x` and go under **GAS on Neo X**. |
| "Duplicate address: …" | The list you pasted names an address twice. | Remove the repeat. |
| "No new addresses were added." | Every address you entered is in the list already. | Nothing. |
| A new invoice does not offer Neo. | The Events on the invoice's page give the reason: every address is reserved or rests after a payment, the node is not available or the plugin is behind, or a token's decimals are not confirmed. | Add addresses, or see [Your own node](#your-own-node). |
| "Node problem: …" on the store page. | The node does not answer, or it is on another network. | Check the JSON-RPC URL on the server page, or clear it to return to the default. |
| "The chain is not being scanned yet." | No store had an address until now, or the node answers but the plugin is far behind it: it is catching up after an outage, or a Neo N3 node of your own lacks ApplicationLogs. | Wait a minute. If it stays, look in the server log for "scan interrupted" and check the node. |
| "Node problem: The listener stands at block …, past the node's newest block, …" | The plugin's place in the chain is ahead of the node. Either the node is behind its chain and still catching up, or the place was saved by version 0.2.0 or earlier while a node of another network was set, or before the chain itself was started anew, as a test network can be. New invoices leave Neo out meanwhile. | A node that is catching up clears it by itself, and with the built-in nodes the plugin asks the other one meanwhile. When the node is up to date, the plugin sees that its place is the wrong one, starts again at the newest block and says so in the server log; settle by hand the invoices paid before that. It tells an up-to-date node by the time of its newest block, so the server's clock must be right to within five minutes. |
| The customer paid, but the invoice is not settled. | Open the transaction in the explorer. Was it sent to the address on the invoice, in a currency the invoice offers, and before BTCPay Server stopped watching? On Neo X, did a contract send it? | Check first that the transaction is not listed on another invoice. If it is not, and the money is at your address, mark the invoice as settled in BTCPay Server yourself. |
| An invoice finds no price for GAS or NEO. | The price source does not answer your server, or the store uses a rate script of its own. | Under the store's **Settings → Rates**, switch on **Advanced rate rule scripting** and put a source that answers your server in place of `binance` in the GAS and NEO lines. A script of your own must price GAS and NEO. |

## Remove the plugin

Open **Plugins → Installed Plugins**, press **Uninstall** under "Neo Payment Watcher" and restart. Do it when no invoice is open: once the plugin is gone, open invoices are no longer watched. Your coins are untouched: the plugin never held them.

## For developers

These are ordinary BTCPay Server payment methods: the Greenfield API creates and reads their invoices by the ids in the table at the top. The [integrator samples](../../samples/README.md) walk through it in C#, JavaScript and PHP: create an invoice in GAS or NEO, learn by webhook that it is paid, and read the payment back with its transaction. Source, tests and CI are in the [repository](../../README.md). The code is MIT licensed.
