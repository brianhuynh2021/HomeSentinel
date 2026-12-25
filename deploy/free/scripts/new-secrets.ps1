# Generates deploy/free/.env.cloud on this PC. Prints names only, never values.
# Run from the repo root in Windows PowerShell:
#   powershell -NoProfile -File deploy\free\scripts\new-secrets.ps1
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
Set-Location $root
$out = Join-Path $root 'deploy\free\.env.cloud'
if (Test-Path $out) { throw "Refusing to overwrite $out. Move it aside yourself if you really want a new file." }

function New-Token([int]$chars) {
    $alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789'
    $bytes = [byte[]]::new($chars)
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    $charsOut = New-Object char[] $chars
    for ($i = 0; $i -lt $chars; $i++) { $charsOut[$i] = $alphabet[$bytes[$i] % $alphabet.Length] }
    return -join $charsOut
}

$user = 'owner'
$password = New-Token 24
$dbPassword = New-Token 32
$signing = New-Token 48
$gateway = New-Token 48
$lines = @(
    "HOMESENTINEL_USER=$user",
    "HOMESENTINEL_PASSWORD=$password",
    'POSTGRES_DB=homesentinel',
    'POSTGRES_USER=homesentinel',
    "POSTGRES_PASSWORD=$dbPassword",
    "DATABASE_URL=Host=postgres;Port=5432;Database=homesentinel;Username=homesentinel;Password=$dbPassword",
    'DB_POOL_MAX=4',
    'KAFKA_BOOTSTRAP=kafka:9092',
    'REDIS_URL=redis:6379',
    'GATEWAY_URL=http://gateway:8080',
    "AUTH_SIGNING_KEY=$signing",
    "GATEWAY_INTERNAL_TOKEN=$gateway",
    'ALLOW_DEMO_BASIC_AUTH=false',
    'API_REQUESTS_PER_MINUTE=600',
    'AUTH_LOGIN_ATTEMPTS_PER_MINUTE=10',
    'GUARD_SMTP_HOST=',
    'GUARD_SMTP_PORT=587',
    'GUARD_SMTP_USER=',
    'GUARD_SMTP_PASSWORD=',
    'GUARD_SMTP_FROM=',
    'LIVE_ICE_URL=',
    'LIVE_ICE_USER=',
    'LIVE_ICE_PASSWORD=',
    'PUSH_SUBJECT=',
    'PUSH_PUBLIC_KEY=',
    'PUSH_PRIVATE_KEY=',
    'HOMESENTINEL_DOMAIN=',
    'ACME_EMAIL='
)
$utf8 = New-Object System.Text.UTF8Encoding $false
[System.IO.File]::WriteAllLines($out, $lines, $utf8)
icacls $out /inheritance:r /grant:r "${env:USERNAME}:(R,W)" | Out-Null
Write-Output "Wrote $($lines.Count) keys to $out"
Write-Output ((($lines | ForEach-Object { ($_ -split '=', 2)[0] })) -join ', ')
Write-Output 'Fill HOMESENTINEL_DOMAIN and ACME_EMAIL before HTTPS. Leave SMTP and TURN empty until those phases.'
