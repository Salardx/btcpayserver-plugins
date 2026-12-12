<?php
// Neo payments through BTCPay Server's Greenfield API, in PHP (8.1 or later, with curl): create an invoice in GAS or NEO,
// learn that it is paid, and read the payment back. webhook.php is the store's webhook in PHP.
//
// Settings, from the environment:
//   BTCPAY_URL              the server, for example https://btcpay.example.com
//   BTCPAY_API_KEY          an API key that may create and view the store's invoices
//   BTCPAY_STORE_ID         the store
//
// Commands; each prints one JSON object per line:
//   php neo-payments.php create <amount> <currency> [payment method] [order id]
//       An invoice that offers one payment method: GAS-NEO by default, NEO-NEO when the currency is NEO.
//   php neo-payments.php wait <invoice id> [seconds]
//       Asks every three seconds until the invoice is settled, expired or invalid (600 seconds at most by default),
//       then lists its payments. Exits with 0 when it is settled.
//
// The whole flow is in ../README.md.
declare(strict_types=1);

require __DIR__ . '/btcpay.php';

function create_invoice(string $amount, string $currency, ?string $paymentMethod, ?string $orderId): int
{
    $paymentMethod ??= strtoupper($currency) === 'NEO' ? 'NEO-NEO' : 'GAS-NEO';
    // One payment method on the invoice. lazyPaymentMethods false makes BTCPay Server give the invoice its Neo address
    // now, so the address and the amount can be read back at once.
    $invoice = greenfield('POST', '/invoices', [
        'amount' => $amount,
        'currency' => $currency,
        'metadata' => ['orderId' => $orderId ?? 'order-' . (int)(microtime(true) * 1000)],
        'checkout' => ['paymentMethods' => [$paymentMethod], 'lazyPaymentMethods' => false, 'expirationMinutes' => 30],
    ]);
    $prompt = null;
    foreach (greenfield('GET', '/invoices/' . rawurlencode($invoice['id']) . '/payment-methods') as $method) {
        if ($method['paymentMethodId'] === $paymentMethod) {
            $prompt = $method;
        }
    }
    if ($prompt === null) {
        throw new RuntimeException("Invoice {$invoice['id']} came without $paymentMethod: every address of the payment method may be held by an open invoice or rest after a payment. Add addresses to it.");
    }
    // What a shop shows instead of redirecting to checkoutLink: the address, the amount and the payment link (a QR code).
    print_json([
        'invoiceId' => $invoice['id'],
        'checkoutLink' => $invoice['checkoutLink'],
        'paymentMethodId' => $paymentMethod,
        'destination' => $prompt['destination'],
        'amount' => $prompt['due'],
        'paymentLink' => $prompt['paymentLink'],
    ]);
    return 0;
}

function wait_for(string $invoiceId, int $seconds): int
{
    $path = '/invoices/' . rawurlencode($invoiceId);
    $deadline = time() + $seconds;
    while (true) {
        // New until the transfer is found. Neo blocks are final, so a payment in full settles the invoice at once.
        $status = greenfield('GET', $path)['status'];
        if (in_array($status, ['Settled', 'Expired', 'Invalid'], true) || time() >= $deadline) {
            break;
        }
        sleep(3);
    }
    $payments = [];
    foreach (greenfield('GET', "$path/payment-methods") as $method) {
        foreach ($method['payments'] ?? [] as $payment) {
            // A Neo payment's id is "<transaction hash>-<index of the transfer in it>-<payment method>"; the index can be -1.
            $payments[] = [
                'paymentMethodId' => $method['paymentMethodId'],
                'transaction' => explode('-', $payment['id'])[0],
                'value' => $payment['value'],
                'status' => $payment['status'],
            ];
        }
    }
    print_json(['invoiceId' => $invoiceId, 'status' => $status, 'payments' => $payments]);
    return $status === 'Settled' ? 0 : 1;
}

$args = array_slice($argv, 1);
$command = $args[0] ?? '';
try {
    // Seconds are a whole number; anything else is a usage error.
    $code = match (true) {
        $command === 'create' && count($args) >= 3 => create_invoice($args[1], $args[2], $args[3] ?? null, $args[4] ?? null),
        $command === 'wait' && count($args) === 2 => wait_for($args[1], 600),
        $command === 'wait' && count($args) === 3 && preg_match('/^\d+$/D', $args[2]) === 1 => wait_for($args[1], (int)$args[2]),
        default => null,
    };
} catch (Throwable $e) {
    fwrite(STDERR, $e->getMessage() . "\n");
    exit(1);
}
if ($code === null) {
    fwrite(STDERR, "usage: php neo-payments.php create <amount> <currency> [payment method] [order id]\n"
        . "       php neo-payments.php wait <invoice id> [seconds]\n");
    exit(2);
}
exit($code);
