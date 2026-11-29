$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

function New-Secret([int] $Bytes = 32) {
    $data = [byte[]]::new($Bytes)
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($data) } finally { $rng.Dispose() }
    [Convert]::ToBase64String($data)
}

if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
    throw 'Docker CLI پیدا نشد. Docker Desktop را اجرا کنید و دوباره تلاش کنید.'
}
docker info *> $null
if ($LASTEXITCODE -ne 0) { throw 'Docker Desktop در حال اجرا نیست. آن را باز کنید و دوباره تلاش کنید.' }

Write-Host 'اطلاعات مدیر اولیه را وارد کنید.' -ForegroundColor Cyan
$email = Read-Host 'ایمیل مدیر'
$displayName = Read-Host 'نام نمایشی مدیر'
$tenantName = Read-Host 'نام سازمان'
$password = Read-Host 'گذرواژه مدیر (حداقل ۱۲ نویسه)'
if ($password.Length -lt 12) { throw 'گذرواژه باید حداقل ۱۲ نویسه باشد.' }
if ([string]::IsNullOrWhiteSpace($email) -or [string]::IsNullOrWhiteSpace($tenantName)) {
    throw 'ایمیل و نام سازمان الزامی‌اند.'
}

$envFile = Join-Path $PSScriptRoot '.env'
if (Test-Path $envFile) {
    throw 'فایل .env موجود است و نصب قبلاً آغاز شده. برای اجرای دوباره سرویس‌ها از docker compose -f compose.yaml up -d استفاده کنید؛ install.ps1 را دوباره اجرا نکنید.'
}
$livekitKey = 'ksc' + ([guid]::NewGuid().ToString('N').Substring(0, 12))
$livekitSecret = New-Secret
$setupToken = New-Secret
$values = @(
    "POSTGRES_PASSWORD=$(New-Secret)",
    "AUTH_SIGNING_KEY=$(New-Secret)",
    "SETUP_TOKEN=$setupToken",
    "LIVEKIT_API_KEY=$livekitKey",
    "LIVEKIT_API_SECRET=$livekitSecret"
)
Set-Content -Path $envFile -Value $values -Encoding ascii

$template = Get-Content (Join-Path $PSScriptRoot 'livekit.yaml.template') -Raw
$rendered = $template.Replace('__LIVEKIT_API_KEY__', $livekitKey).Replace('__LIVEKIT_API_SECRET__', $livekitSecret)
Set-Content -Path (Join-Path $PSScriptRoot 'livekit.yaml') -Value $rendered -Encoding ascii

Write-Host 'در حال دریافت imageها و اجرای سامانه؛ اجرای اول ممکن است چند دقیقه طول بکشد...' -ForegroundColor Cyan
docker compose -f compose.yaml up -d --build
if ($LASTEXITCODE -ne 0) { throw 'راه‌اندازی Docker ناموفق بود. گزارش را با docker compose -f compose.yaml logs بررسی کنید.' }

$ready = $false
for ($i = 0; $i -lt 90; $i++) {
    try {
        Invoke-RestMethod -Uri 'http://localhost:5227/health/live' -TimeoutSec 2 | Out-Null
        $ready = $true
        break
    } catch { Start-Sleep -Seconds 2 }
}
if (-not $ready) { throw 'API آماده نشد. گزارش را با docker compose -f compose.yaml logs api بررسی کنید.' }

$headers = @{ 'X-Setup-Token' = $setupToken }
$body = @{
    tenantName = $tenantName
    slug = 'demo'
    timeZoneId = 'Asia/Tehran'
    email = $email
    displayName = $displayName
    password = $password
} | ConvertTo-Json
try {
    Invoke-RestMethod -Method Post -Uri 'http://localhost:5227/api/v1/setup' -Headers $headers -ContentType 'application/json' -Body $body | Out-Null
} catch {
    throw "ساخت مدیر اولیه ناموفق بود: $($_.Exception.Message) . فایل .env را نگه دارید و گزارش سرویس API را بررسی کنید؛ install.ps1 را دوباره اجرا نکنید."
}

$values = $values | ForEach-Object { if ($_ -like 'SETUP_TOKEN=*') { 'SETUP_TOKEN=' } else { $_ } }
Set-Content -Path $envFile -Value $values -Encoding ascii
docker compose -f compose.yaml up -d api
if ($LASTEXITCODE -ne 0) { throw 'حذف توکن راه‌اندازی انجام نشد؛ فایل .env را بررسی کنید.' }

Write-Host ''
Write-Host 'سامانه آماده است: http://localhost:5272' -ForegroundColor Green
Write-Host "ورود: $email"
Write-Host 'گذرواژه همان مقداری است که در نصب وارد کردید.'
Write-Host 'برای توقف: docker compose -f compose.yaml down  |  داده‌ها در volumeها باقی می‌مانند.'
