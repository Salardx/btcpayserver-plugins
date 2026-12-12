<?php
// Shared by neo-payments.php and webhook.php: the settings, one call of BTCPay Server's Greenfield API, and the check of
// a webhook's signature. PHP 8.1 or later, with the curl extension.
declare(strict_types=1);

function setting(string $name): string
{
    $value = getenv($name);
    if ($value === false || $value === '') {
        throw new RuntimeException("Set $name.");
    }
    return $value;
}

/** One Greenfield call on the store; the answer decoded as arrays. */
function greenfield(string $method, string $path, ?array $body = null): mixed
{
    $url = rtrim(setting('BTCPAY_URL'), '/') . '/api/v1/stores/' . rawurlencode(setting('BTCPAY_STORE_ID')) . $path;
    $curl = curl_init($url);
    curl_setopt_array($curl, [
        CURLOPT_CUSTOMREQUEST => $method,
        CURLOPT_RETURNTRANSFER => true,
        CURLOPT_TIMEOUT => 30,
        CURLOPT_HTTPHEADER => ['Authorization: token ' . setting('BTCPAY_API_KEY'), 'Content-Type: application/json'],
    ]);
    if ($body !== null) {
        curl_setopt($curl, CURLOPT_POSTFIELDS, json_encode($body, JSON_THROW_ON_ERROR | JSON_UNESCAPED_SLASHES));
    }
    $text = curl_exec($curl);
    if ($text === false) {
        throw new RuntimeException("$method $path: " . curl_error($curl));
    }
    $status = curl_getinfo($curl, CURLINFO_RESPONSE_CODE);
    if ($status < 200 || $status >= 300) {
        throw new RuntimeException("$method $path: HTTP $status $text");
    }
    return $text === '' ? null : json_decode($text, true, 512, JSON_THROW_ON_ERROR);
}

/** BTCPay Server signs each delivery: "BTCPay-Sig: sha256=<HMAC-SHA256 of the body with the webhook's secret, in hex>". */
function signature_matches(string $body, ?string $header, string $secret): bool
{
    if ($header === null || !str_starts_with($header, 'sha256=')) {
        return false;
    }
    return hash_equals(hash_hmac('sha256', $body, $secret), strtolower(substr($header, strlen('sha256='))));
}

/** One JSON object per line, on standard output (also under `php -S`, which has no STDOUT constant). */
function print_json(array $value): void
{
    file_put_contents('php://stdout', json_encode($value, JSON_UNESCAPED_SLASHES) . "\n");
}
