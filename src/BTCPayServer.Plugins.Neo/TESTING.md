# Testing the Neo plugin

A short path through the plugin for anyone who wants to try it before trusting it, for example to review it. It takes about fifteen minutes. The full merchant guide is the [README](README.md), and a recording of three testnet invoices being paid (by a script) is at https://youtu.be/NRRnCyTeZqY.

You need a BTCPay Server, version 2.4.7 or later, where you are a server administrator. The plugin asks for receiving addresses only, never a key, and it holds no money: payments go straight to your wallet.

## Mainnet or testnet

The plugin follows BTCPay Server's own network setting.

- **Mainnet, on the server you already run.** Make a separate store for the test. You need a Neo N3 wallet (NeoLine in the browser, OneGate or Neon on a phone) and less than a dollar of GAS.
- **Testnet or regtest.** A BTCPay Server started on testnet or regtest uses the Neo N3 testnet and the Neo X testnet, and its payment methods are named with "(testnet)" at the end, for example **GAS on Neo N3 (testnet)**. Test coins are free from NGD's faucet, https://neoxwish.ngd.network: 1 GAS and 1 NEO on Neo N3, or 0.2 GAS on Neo X, per address every 24 hours. Switch your Neo N3 wallet to the testnet.

## 1. Install

1. Open https://plugin-builder.btcpayserver.org/public/plugins/neo-payments and press **Download**. You get `BTCPayServer.Plugins.Neo.btcpay`. Upload it under exactly that name: BTCPay Server names the plugin after the file, and a copy saved as `BTCPayServer.Plugins.Neo (1).btcpay` installs but never loads.
2. In BTCPay Server open the **Plugins** menu at the top right and choose **Installed Plugins**. Press **Upload Plugin**, choose the file and press **Upload**.
3. Restart BTCPay Server when the page offers **Restart now**.

After the restart every store has **Neo** under **Wallets**, and the **Server Settings** menu has **Neo N3** and **Neo X**.

## 2. Add addresses

1. In the test store open **Wallets → Neo → GAS on Neo N3**.
2. Paste four or five receiving addresses and press **Add address(es)**. Leave out the address you will pay from (new accounts in the same wallet will do): a transfer from an address to itself never counts. Each invoice holds one address of each chain it offers, until fifteen minutes after its last payment, and an unpaid one for about a day; with fewer addresses you wait between the invoices below.
3. Check that **Enabled** is switched on and press **Save**.
4. After a minute, reload the page. It should read "Node connected. Last block scanned: …, chain tip: …". Create invoices only then: until it does, new invoices leave Neo out.

Worth a try: add one of your addresses with one character changed. Its checksum fails, and the page refuses it with "Address 1 is not a valid Neo N3 address."

## 3. Pay an invoice

1. Create an invoice for a small amount, for example 0.50 USD, and open its checkout. It shows the amount in GAS, the address and a QR code.
2. Send exactly that amount of GAS to that address from another address: scan the QR code with a wallet that reads it, or copy the address and the amount into your wallet.
3. Neo N3 makes a block about every three seconds, and a block is final as soon as it exists. The invoice is settled right away, with no confirmations to wait for.
4. On the invoice's page, **Neo payments** lists the payment: the payment method, the receiving address, the transaction with a link to Dora, the block and the amount.

If BTCPay Server refuses the invoice, its error ("Error retrieving a matching payment method or rate." and a line per payment method) says why. If the invoice is created but its checkout offers no GAS, the invoice's **Events** say why. Either way, see [When something is not right](README.md#when-something-is-not-right). On a server in the United States, Binance, the default price source for GAS, does not answer: under the store's **Settings → Rates**, switch on **Advanced rate rule scripting** and put a source that answers your server in place of `binance` in the GAS and NEO lines.

## More to try

- **Neo X:** add an address from MetaMask or another Ethereum-style wallet under **GAS on Neo X** and pay an invoice there. Neo X is chain 47763 on mainnet and chain 12227332 on the testnet, whose RPC is https://neoxt4seed1.ngd.network if your wallet does not know it yet.
- **A payment in two parts:** pay half. The invoice stays open, and a second transfer to the same address completes it.
- **NEO:** list the same Neo N3 addresses under **NEO on Neo N3**. NEO comes in whole units, so the invoice asks for a whole number of NEO, rounded up, and BTCPay Server books the difference as rounding.
- **Removal:** **Plugins → Installed Plugins → Uninstall**, then restart. Your coins stay where they are; the plugin never held them.

## Questions and reviews

Problems and questions go to an [issue in this repository](https://github.com/Salardx/btcpayserver-plugins/issues) or to @salardx on Telegram.

To be listed in BTCPay Server's plugin directory, a plugin needs a public review "from a reputable Bitcoiner who tested the plugin", posted on Nostr, on X or on a website. The plugin's page on the builder takes reviews too. If you write one, honestly and in your own words, please send us the link.
