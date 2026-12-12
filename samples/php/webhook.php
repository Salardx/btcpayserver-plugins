<?php
// The store's webhook in PHP. Serve this file from your web server (or try it with `php -S 127.0.0.1:8093 webhook.php`)
// and point the store's webhook at it, with the same secret in BTCPAY_WEBHOOK_SECRET. It checks each delivery's
// signature, and on InvoiceSettled asks the API for the invoice before the order would be fulfilled. Each delivery is
// logged as one JSON object per line on standard output.
//
// Settings, from the environment: BTCPAY_URL, BTCPAY_API_KEY, BTCPAY_STORE_ID (as for neo-payments.php) and
// BTCPAY_WEBHOOK_SECRET.
declare(strict_types=1);

require __DIR__ . '/btcpay.php';

if ($_SERVER['REQUEST_METHOD'] !== 'POST') {
    http_response_code(405);
    return;
}
try {
    $body = (string)file_get_contents('php://input');
    if (!signature_matches($body, $_SERVER['HTTP_BTCPAY_SIG'] ?? null, setting('BTCPAY_WEBHOOK_SECRET'))) {
        print_json(['signature' => 'invalid']);
        http_response_code(401);
        return;
    }
    $delivery = json_decode($body, true, 512, JSON_THROW_ON_ERROR);
    $type = $delivery['type'] ?? null;
    $invoiceId = $delivery['invoiceId'] ?? null;
    if ($type === 'InvoiceSettled' && $invoiceId !== null) {
        // The message says the invoice is settled; the API confirms it before the order is fulfilled. Fulfil each order
        // once: a message can come twice.
        $invoice = greenfield('GET', '/invoices/' . rawurlencode($invoiceId));
        print_json([
            'event' => $type,
            'invoiceId' => $invoiceId,
            'deliveryId' => $delivery['deliveryId'] ?? null,
            'signature' => 'valid',
            'invoiceStatus' => $invoice['status'],
            'orderId' => $invoice['metadata']['orderId'] ?? null,
        ]);
    } else {
        print_json(['event' => $type, 'invoiceId' => $invoiceId, 'deliveryId' => $delivery['deliveryId'] ?? null, 'signature' => 'valid']);
    }
    http_response_code(200);
} catch (Throwable $e) {
    // A 5xx answer asks BTCPay Server to deliver the message again later (if the webhook's automatic redelivery is on).
    error_log($e->getMessage());
    http_response_code(500);
}
