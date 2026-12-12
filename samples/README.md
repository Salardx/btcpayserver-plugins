# Neo payments through BTCPay Server's API: integrator samples

The Neo plugin adds payment methods to BTCPay Server; an integration needs nothing from the plugin itself. A shop's backend, an invoicing tool or a game server uses BTCPay Server's ordinary [Greenfield API](https://docs.btcpayserver.org/API/Greenfield/v1/): it creates an invoice in GAS or NEO, shows the customer where to pay, learns that the invoice is paid, and reads the payment back with its transaction.

The samples do exactly that in three languages, each with nothing beyond the language itself:

| Sample | Needs | Files |
| --- | --- | --- |
| C# | .NET 10 | [`csharp/Program.cs`](csharp/Program.cs) |
| JavaScript | Node 18 or later | [`javascript/neo-payments.mjs`](javascript/neo-payments.mjs) |
| PHP | PHP 8.1 or later with curl | [`php/neo-payments.php`](php/neo-payments.php), [`php/webhook.php`](php/webhook.php), [`php/btcpay.php`](php/btcpay.php) |

Every push runs all three against a real BTCPay Server with the plugin (see [How the samples are tested](#how-the-samples-are-tested)).

## What you need

- **BTCPay Server 2.4.7 or later with the Neo plugin**, and a store with **GAS on Neo N3** enabled and your Neo N3 addresses added (for NEO invoices also **NEO on Neo N3**; the same addresses can serve both). The plugin's guide shows how: [Set up a store](../src/BTCPayServer.Plugins.Neo/README.md#set-up-a-store), and [How many addresses](../src/BTCPayServer.Plugins.Neo/README.md#how-many-addresses) for how many.
- **An API key** with two permissions on the store, and nothing more: `btcpay.store.cancreateinvoice` (create invoices) and `btcpay.store.canviewinvoices` (view invoices). Create it under **API Keys** in your account's settings. Keep it on your server: whoever holds it can create and read the store's invoices, though not move any money (nobody can through BTCPay Server: the plugin holds no key).
- **The store's id**: it is in the address bar of every page of the store (`/stores/<store id>/...`).
- **For the webhook**: a URL of yours that BTCPay Server can reach. Create the webhook in the store's settings, under **Webhooks**, keep the secret it shows, and switch on **Automatic redelivery** (see step 3 below). BTCPay Server sends webhooks to public addresses only: a receiver on the server's own machine or network needs its address in the server's `ssrfexceptions` setting (`--ssrfexceptions` or `BTCPAY_SSRFEXCEPTIONS`, for example `127.0.0.1` or `10.0.0.5:8080`).

## Payment method ids

An invoice names the Neo payment methods it offers by these ids (from the [plugin's guide](../src/BTCPayServer.Plugins.Neo/README.md#payment-methods)):

| Payment method | Id |
| --- | --- |
| GAS on Neo N3 | `GAS-NEO` |
| NEO on Neo N3 (whole NEO only) | `NEO-NEO` |
| bNEO on Neo N3 | `BNEO-NEO` |
| GAS on Neo X | `GAS-NEOX` |
| a token the server names | `CODE-NEO` or `CODE-NEOX` |

## The flow

Every call carries `Authorization: token <API key>` and goes to `https://<your server>/api/v1/stores/<store id>/...`.

### 1. Create the invoice

`POST /api/v1/stores/{storeId}/invoices`

```json
{
  "amount": "1.5",
  "currency": "GAS",
  "metadata": { "orderId": "order-1001" },
  "checkout": { "paymentMethods": ["GAS-NEO"], "lazyPaymentMethods": false, "expirationMinutes": 30 }
}
```

- `currency` is what the price is written in. Paid in that same currency, GAS or NEO, the customer pays that very amount (in NEO rounded up to a whole NEO); otherwise, as for a price in USD or EUR, the store's rate rules convert it (see [Prices](../src/BTCPayServer.Plugins.Neo/README.md#prices) in the plugin's guide).
- `paymentMethods` keeps the invoice to Neo. Leave it out and the invoice offers every payment method of the store.
- `lazyPaymentMethods: false` makes BTCPay Server give the invoice its Neo address at once, whatever the store's own setting, so step 2 can read it. With `true` the address is given when the checkout first shows the method (for an invoice in Neo alone, as soon as the customer opens it), or when your backend calls `POST /api/v1/stores/{storeId}/invoices/{invoiceId}/payment-methods/GAS-NEO/activate`.
- Write amounts as strings: GAS has eight decimals, and BTCPay Server answers with strings too.

The answer carries the invoice's `id` and its `checkoutLink`.

### 2. Show the customer where to pay

Either send the customer to `checkoutLink`, BTCPay Server's checkout page (amount, address, QR code, and it turns to paid by itself), or show the payment in your own page. For that, `GET /api/v1/stores/{storeId}/invoices/{invoiceId}/payment-methods` lists the invoice's payment methods; the entry whose `paymentMethodId` is `GAS-NEO` holds:

| Field | Example | Meaning |
| --- | --- | --- |
| `destination` | `NQGp42c1jC2Uom7bpLRsMseSSNk2A6vx2x` | the Neo N3 address this invoice holds |
| `due` | `"1.5"` | what is left to pay, in GAS |
| `paymentLink` | `neo:NQGp…?asset=gas&amount=1.5` | the same as a link, for a QR code that a Neo wallet scans |

The customer sends exactly that amount to that address.

### 3. Learn that it is paid

**With the store's webhook (recommended).** BTCPay Server posts a JSON message to your URL for each event of the store's invoices: `InvoiceReceivedPayment`, `InvoiceSettled`, `InvoiceExpired`, `InvoiceInvalid` and others. Before you trust a message:

1. Check its signature. The header `BTCPay-Sig` is `sha256=` followed by the HMAC-SHA256 of the raw body, keyed with the webhook's secret, in hex. Compute it over the bytes you received, before any parsing, and compare in constant time.
2. On `InvoiceSettled`, ask the API for the invoice (`GET /api/v1/stores/{storeId}/invoices/{invoiceId}`) and fulfil the order when its `status` is `Settled`.
3. Answer with a 2xx status quickly. With **Automatic redelivery** on (a switch on the webhook's page, off there for a new webhook; on by default for a webhook created through the API), BTCPay Server delivers a message again if the answer is a 5xx, 408 or 429, or if none comes: up to eight more times over about an hour, each with a new `deliveryId` and `isRedelivery: true`. Other answers, 401 included, are not retried, so answer 5xx for a failure that should be. The webhook's page lists the deliveries and can send one again by hand. A message can arrive twice: fulfil each order once.

**By asking.** `GET /api/v1/stores/{storeId}/invoices/{invoiceId}` until `status` is `Settled`, `Expired` or `Invalid`. A few seconds between calls is enough.

Neo N3 and Neo X blocks are final as soon as they exist, so an invoice paid in full goes from `New` to `Settled` at once, with no `Processing` stage of confirmations in between. The webhook still sends `InvoiceProcessing` (paid in full) just before `InvoiceSettled`: fulfil the order on `InvoiceSettled`.

### 4. Read the payment back

The same `payment-methods` call lists each method's `payments`:

| Field | Example | Meaning |
| --- | --- | --- |
| `id` | `0x1d01…501e-0-GAS-NEO` | the transaction hash, the transfer's index within it (on Neo N3 its notification, on Neo X its log, or -1 for GAS sent as Neo X's own coin), and the payment method, joined by `-`; the hash is the part before the first `-` |
| `value` | `"1.5"` | the amount received |
| `status` | `Settled` | |
| `receivedDate` | `1765531200` | Unix time |

The transaction hash opens on Dora: `https://dora.coz.io/transaction/neo3/mainnet/<hash>` (`neo3/testnet` on a testnet server). A Neo X payment opens on the Neo X explorer.

## What is different with Neo

- **One address per open invoice.** Each open invoice holds one address of the payment method's list, and an address rests for fifteen minutes after a payment. When no address is free, BTCPay Server refuses an invoice that offers no other payment method, with `Error retrieving a matching payment method or rate.`, and leaves Neo out of an invoice that offers others. List enough addresses for the invoices you have open at once ([How many addresses](../src/BTCPayServer.Plugins.Neo/README.md#how-many-addresses)).
- **NEO comes in whole units.** An invoice paid in NEO asks for a whole number of NEO, rounded up ([NEO comes in whole units](../src/BTCPayServer.Plugins.Neo/README.md#neo-comes-in-whole-units)).
- **Each invoice is paid once, to the address it shows.** What happens with a payment in part, too much, twice or late is in [When a customer pays](../src/BTCPayServer.Plugins.Neo/README.md#when-a-customer-pays).
- **The payment method is offered once the chain is read.** For up to a minute or two after the payment method is enabled, or after BTCPay Server starts, it is not offered yet; an invoice created then fails the same way as when no address is free.

## Run the samples

All three take the same settings from the environment and print one JSON object per line.

```sh
export BTCPAY_URL=https://btcpay.example.com
export BTCPAY_API_KEY=...            # create and view invoices, on the store
export BTCPAY_STORE_ID=...
export BTCPAY_WEBHOOK_SECRET=...     # for the webhook receivers only
```

| Step | C# (in `samples/csharp`) | JavaScript | PHP |
| --- | --- | --- | --- |
| Create an invoice | `dotnet run -- create 1.5 GAS` | `node samples/javascript/neo-payments.mjs create 1.5 GAS` | `php samples/php/neo-payments.php create 1.5 GAS` |
| Wait until it is paid | `dotnet run -- wait <invoice id>` | `node samples/javascript/neo-payments.mjs wait <invoice id>` | `php samples/php/neo-payments.php wait <invoice id>` |
| Receive the webhook | `dotnet run -- listen 8091` | `node samples/javascript/neo-payments.mjs listen 8092` | `php -S 127.0.0.1:8093 samples/php/webhook.php` |

`create` takes an amount, a currency and, optionally, the payment method (`GAS-NEO` by default, `NEO-NEO` when the currency is NEO) and an order id:

```console
$ node samples/javascript/neo-payments.mjs create 1 NEO
{"invoiceId":"7VtYb3N8X7FQd5R4kRPmhN","checkoutLink":"https://btcpay.example.com/i/7VtYb3N8X7FQd5R4kRPmhN","paymentMethodId":"NEO-NEO","destination":"NQGp42c1jC2Uom7bpLRsMseSSNk2A6vx2x","amount":"1","paymentLink":"neo:NQGp42c1jC2Uom7bpLRsMseSSNk2A6vx2x?asset=neo&amount=1"}
$ node samples/javascript/neo-payments.mjs wait 7VtYb3N8X7FQd5R4kRPmhN
{"invoiceId":"7VtYb3N8X7FQd5R4kRPmhN","status":"Settled","payments":[{"paymentMethodId":"NEO-NEO","transaction":"0x04a1…fe3b","value":"1","status":"Settled"}]}
```

The webhook receivers listen on `127.0.0.1`, for a test on the same machine as the server, which delivers there only when its `ssrfexceptions` setting names `127.0.0.1` (DemoHost below does) or its SSRF protection is off. In production the webhook is an endpoint of your web application behind HTTPS: the receivers show what it does (check the signature, then ask the API) in a few lines.

## Try it without coins

`demo/DemoHost` runs BTCPay Server with the plugin on your machine, and lets its webhooks go to `127.0.0.1`. With `DEMO_FAKE_NEO=1` it reads Neo N3 from a fake chain inside the same process instead of the public testnet: a block every three seconds, and a transfer is one call to its control address. It needs PostgreSQL, whose user may create databases.

```sh
DEMO_FAKE_NEO=1 DEMO_POSTGRES="Host=127.0.0.1;Port=5432;Username=postgres" dotnet run --project demo/DemoHost
# prints an admin login (also in demo-host.json) and the control address, port 14143

# after creating an invoice: "pay" it, as a customer's wallet would
curl -X POST http://127.0.0.1:14143/neo/transfer -d '{"to":"<destination>","amount":"1.5","asset":"GAS"}'
# {"txid":"0x...","block":123}
```

Log in with the printed account, create a store, add a few Neo N3 addresses under **GAS on Neo N3 (testnet)**, create an API key, and run the samples against `http://127.0.0.1:14142`. Any valid Neo N3 address will do: on the fake chain nobody needs its key.

## How the samples are tested

The `samples` job in [`.github/workflows/build.yml`](../.github/workflows/build.yml) builds DemoHost and the C# sample, checks the samples' format and syntax, and starts DemoHost with `DEMO_FAKE_NEO=1`. Then [`ci/run.mjs`](ci/run.mjs) makes a store with eight Neo N3 addresses for GAS and NEO and an API key that may only create and view the store's invoices, and for each language:

1. starts the sample's webhook receiver, registers a webhook for it, and checks that a delivery with a wrong signature is refused with 401;
2. creates an invoice for 1.5 GAS with the sample and checks what it printed: the payment method, an address from the store's list, the amount and the payment link;
3. pays it on the fake chain, waits for it with the sample, and checks the payment it read back: one payment, its transaction is the one sent, its amount is 1.5;
4. checks that the receiver got the signed `InvoiceSettled` delivery and that the invoice it then read from the API is settled and carries the order id;
5. does the same with an invoice for 1 NEO.

The server is BTCPay Server 2.4.7 with the plugin, the same code a merchant runs, here in its development mode on a test network and with webhooks to `127.0.0.1` allowed; only the chain is a fake one. Real payments on the public Neo N3 testnet, through the same plugin, are in the [recording](https://youtu.be/NRRnCyTeZqY) that the [test guide](../src/BTCPayServer.Plugins.Neo/TESTING.md) links.
