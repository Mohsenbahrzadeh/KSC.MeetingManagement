$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$out = Join-Path $repo "artifacts\ksc-meeting-demo-$stamp"
$package = Join-Path $out 'KSC-Meeting-Docker'
New-Item -ItemType Directory -Force -Path (Join-Path $package 'publish'), (Join-Path $package 'deploy\docker') | Out-Null

Write-Host 'Publishing Linux x64 application binaries...'
dotnet publish (Join-Path $repo 'src\KSC.MeetingManagement.Api\KSC.MeetingManagement.Api.csproj') -c Release -r linux-x64 --self-contained false -o (Join-Path $package 'publish\api')
if ($LASTEXITCODE -ne 0) { throw 'API publish failed.' }
dotnet publish (Join-Path $repo 'src\KSC.MeetingManagement.Web\KSC.MeetingManagement.Web.csproj') -c Release -r linux-x64 --self-contained false -o (Join-Path $package 'publish\web')
if ($LASTEXITCODE -ne 0) { throw 'Web publish failed.' }

Copy-Item (Join-Path $PSScriptRoot 'Dockerfile.api') (Join-Path $package 'deploy\docker\')
Copy-Item (Join-Path $PSScriptRoot 'Dockerfile.web') (Join-Path $package 'deploy\docker\')
Copy-Item (Join-Path $PSScriptRoot 'compose.yaml') (Join-Path $package 'deploy\docker\')
Copy-Item (Join-Path $PSScriptRoot 'livekit.yaml.template') (Join-Path $package 'deploy\docker\')
Copy-Item (Join-Path $PSScriptRoot 'install.ps1') (Join-Path $package 'deploy\docker\')
Copy-Item (Join-Path $PSScriptRoot 'stop.ps1') (Join-Path $package 'deploy\docker\')
Copy-Item (Join-Path $PSScriptRoot 'README.md') (Join-Path $package 'README.txt')

$zip = Join-Path $out 'KSC-Meeting-Docker.zip'
Compress-Archive -Path (Join-Path $package '*') -DestinationPath $zip
Write-Host "Package created: $zip" -ForegroundColor Green
