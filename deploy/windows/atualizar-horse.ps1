<#
.SYNOPSIS
  Atualiza o Servidor Horse LSI na VM Windows a partir do Git
  (RDP, SSH ou GitHub Actions). Nao usar #Requires Admin — quebra SSH/Actions.

.DESCRIPTION
  1) Para o serviço
  2) git pull
  3) dotnet publish
  4) Restaura conexao.conf / appsettings de C:\apps\horse-config
  5) Sobe o serviço de novo
#>
param(
    [string]$RepoPath = 'C:\apps\servidor-horse-lsi',
    [string]$PublishPath = 'C:\apps\horse-publish',
    [string]$ConfigPath = 'C:\apps\horse-config',
    [string]$ServiceName = 'ServidorHorseLsi',
    [string]$Branch = 'main'
)

$ErrorActionPreference = 'Stop'

function Write-Step([string]$msg) {
    Write-Host ""
    Write-Host "==> $msg" -ForegroundColor Cyan
}

Write-Step "Validando pastas"
if (-not (Test-Path $RepoPath)) { throw "Repo nao encontrado: $RepoPath" }
if (-not (Test-Path (Join-Path $RepoPath 'ServidorHorseLsi.Api'))) {
    throw "Pasta ServidorHorseLsi.Api nao encontrada em $RepoPath"
}

New-Item -ItemType Directory -Force -Path $PublishPath | Out-Null
New-Item -ItemType Directory -Force -Path $ConfigPath | Out-Null

$nssm = 'C:\apps\nssm\nssm.exe'

Write-Step "Parando servico $ServiceName (se existir)"
$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($svc) {
    if ($svc.Status -ne 'Stopped') {
        if (Test-Path $nssm) {
            & $nssm stop $ServiceName confirm
        }
        else {
            Stop-Service -Name $ServiceName -Force
        }
        Start-Sleep -Seconds 2
    }
}
else {
    Get-Process -Name 'ServidorHorseLsi.Api' -ErrorAction SilentlyContinue | Stop-Process -Force
}

Write-Step "git fetch + reset para origin/$Branch"
Push-Location $RepoPath
try {
    git fetch origin
    git checkout $Branch
    git reset --hard "origin/$Branch"
}
finally {
    Pop-Location
}

Write-Step "dotnet publish Release -> $PublishPath"
$csproj = Join-Path $RepoPath 'ServidorHorseLsi.Api\ServidorHorseLsi.Api.csproj'
dotnet publish $csproj -c Release -r win-x64 --self-contained true -o $PublishPath
if ($LASTEXITCODE -ne 0) { throw "dotnet publish falhou (exit $LASTEXITCODE)" }

Write-Step "Restaurando configs de $ConfigPath"
$configFiles = @('conexao.conf', 'appsettings.json', 'appsettings.Production.json')
foreach ($f in $configFiles) {
    $src = Join-Path $ConfigPath $f
    if (Test-Path $src) {
        Copy-Item -Force $src (Join-Path $PublishPath $f)
        Write-Host "  OK: $f"
    }
    else {
        Write-Host "  (ausente, pulando) $f" -ForegroundColor Yellow
    }
}

Write-Step "Iniciando servico $ServiceName"
$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($svc) {
    if (Test-Path $nssm) {
        & $nssm start $ServiceName
    }
    else {
        Start-Service -Name $ServiceName
    }
    Start-Sleep -Seconds 2
    Get-Service -Name $ServiceName | Format-Table Name, Status -AutoSize
}
else {
    Write-Host "Servico $ServiceName nao existe ainda. Rode instalar-servico-horse.ps1" -ForegroundColor Yellow
    Write-Host "Enquanto isso, pode iniciar manualmente:"
    Write-Host "  & '$PublishPath\ServidorHorseLsi.Api.exe'"
}

Write-Step "Atualizacao concluida"
Write-Host "Publish: $PublishPath"
Write-Host "Teste:  http://localhost:9001/swagger  (ajuste a porta se necessario)"
