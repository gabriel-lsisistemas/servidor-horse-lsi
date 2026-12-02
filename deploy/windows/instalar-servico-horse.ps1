#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Instala o Servidor Horse LSI como serviço Windows (NSSM).

.DESCRIPTION
  Baixa o NSSM (se nao existir), cria o serviço apontando para o exe publicado
  e configura restart automatico.
#>
param(
    [string]$PublishPath = 'C:\apps\horse-publish',
    [string]$ServiceName = 'ServidorHorseLsi',
    [string]$NssmDir = 'C:\apps\nssm',
    [string]$DisplayName = 'Servidor Horse LSI API'
)

$ErrorActionPreference = 'Stop'

$exe = Join-Path $PublishPath 'ServidorHorseLsi.Api.exe'
if (-not (Test-Path $exe)) {
    throw "Exe nao encontrado: $exe. Rode atualizar-horse.ps1 antes."
}

New-Item -ItemType Directory -Force -Path $NssmDir | Out-Null
$nssm = Join-Path $NssmDir 'nssm.exe'

if (-not (Test-Path $nssm)) {
    Write-Host "==> Baixando NSSM..." -ForegroundColor Cyan
    # VMs antigas falham no TLS padrao do PowerShell 5
    try {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    } catch {}

    $zip = Join-Path $env:TEMP 'nssm.zip'
    $urls = @(
        'https://nssm.cc/release/nssm-2.24.zip',
        'https://github.com/kipters/nssm/releases/download/v2.24-101-g897c7ad/nssm-2.24-101-g897c7ad.zip'
    )

    $baixou = $false
    foreach ($url in $urls) {
        try {
            Write-Host "  Tentando $url"
            Invoke-WebRequest -Uri $url -OutFile $zip -UseBasicParsing
            $baixou = $true
            break
        }
        catch {
            Write-Host "  Falhou: $($_.Exception.Message)" -ForegroundColor Yellow
        }
    }

    if (-not $baixou) {
        throw @"
Nao foi possivel baixar o NSSM (SSL/rede).

Faca no seu PC:
  1) Baixe https://nssm.cc/release/nssm-2.24.zip
  2) Extraia e copie nssm-2.24\win64\nssm.exe
  3) Cole em C:\apps\nssm\nssm.exe na VM

Depois rode de novo:
  .\deploy\windows\instalar-servico-horse.ps1
"@
    }

    $extract = Join-Path $env:TEMP 'nssm-extract'
    if (Test-Path $extract) { Remove-Item -Recurse -Force $extract }
    Expand-Archive -Path $zip -DestinationPath $extract
    $found = Get-ChildItem -Path $extract -Recurse -Filter 'nssm.exe' |
        Where-Object { $_.FullName -match '\\win64\\nssm.exe$' } |
        Select-Object -First 1
    if (-not $found) {
        $found = Get-ChildItem -Path $extract -Recurse -Filter 'nssm.exe' | Select-Object -First 1
    }
    if (-not $found) { throw 'nssm.exe nao encontrado no zip' }
    Copy-Item -Force $found.FullName $nssm
}

$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing) {
    Write-Host "==> Removendo servico antigo $ServiceName..." -ForegroundColor Yellow
    & $nssm stop $ServiceName confirm
    & $nssm remove $ServiceName confirm
    Start-Sleep -Seconds 1
}

Write-Host "==> Instalando servico $ServiceName" -ForegroundColor Cyan
& $nssm install $ServiceName $exe
& $nssm set $ServiceName AppDirectory $PublishPath
& $nssm set $ServiceName DisplayName $DisplayName
& $nssm set $ServiceName Start SERVICE_AUTO_START
& $nssm set $ServiceName AppStdout (Join-Path $PublishPath 'logs\stdout.log')
& $nssm set $ServiceName AppStderr (Join-Path $PublishPath 'logs\stderr.log')
& $nssm set $ServiceName AppRotateFiles 1
& $nssm set $ServiceName AppRestartDelay 5000

New-Item -ItemType Directory -Force -Path (Join-Path $PublishPath 'logs') | Out-Null

& $nssm start $ServiceName
Start-Sleep -Seconds 2
Get-Service -Name $ServiceName | Format-Table Name, Status -AutoSize

Write-Host ""
Write-Host "Pronto. Comandos uteis:"
Write-Host "  Restart-Service $ServiceName"
Write-Host "  Stop-Service $ServiceName"
Write-Host "  Get-Content '$PublishPath\logs\stdout.log' -Tail 50"
