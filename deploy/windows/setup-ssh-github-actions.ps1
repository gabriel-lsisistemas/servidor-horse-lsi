#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Prepara a VM Windows para deploy via GitHub Actions (OpenSSH + authorized_keys).

.PARAMETER PubKey
  Conteudo da chave publica (uma linha começando com ssh-rsa / ssh-ed25519).
  Ex.: .\setup-ssh-github-actions.ps1 -PubKey "ssh-ed25519 AAAA... github-actions-horse"
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$PubKey
)

$ErrorActionPreference = 'Stop'

Write-Host "==> Instalando OpenSSH Server (se necessario)" -ForegroundColor Cyan
$cap = Get-WindowsCapability -Online | Where-Object Name -like 'OpenSSH.Server*'
if ($cap -and $cap.State -ne 'Installed') {
    Add-WindowsCapability -Online -Name $cap.Name
}

Write-Host "==> Iniciando servico sshd"
Start-Service sshd -ErrorAction SilentlyContinue
Set-Service -Name sshd -StartupType Automatic

Write-Host "==> Firewall porta 22"
if (-not (Get-NetFirewallRule -Name 'sshd' -ErrorAction SilentlyContinue)) {
    New-NetFirewallRule -Name sshd -DisplayName 'OpenSSH Server (sshd)' `
        -Enabled True -Direction Inbound -Protocol TCP -Action Allow -LocalPort 22 | Out-Null
}

$authFile = 'C:\ProgramData\ssh\administrators_authorized_keys'
New-Item -ItemType Directory -Force -Path 'C:\ProgramData\ssh' | Out-Null

$line = $PubKey.Trim()
$existing = ''
if (Test-Path $authFile) {
    $existing = Get-Content $authFile -Raw
}
if ($existing -notmatch [regex]::Escape($line)) {
    Add-Content -Path $authFile -Value $line
    Write-Host "  Chave adicionada em $authFile"
}
else {
    Write-Host "  Chave ja existia em $authFile"
}

# ACL exigida pelo OpenSSH no Windows para contas Administrators
icacls $authFile /inheritance:r | Out-Null
icacls $authFile /grant "Administrators:F" | Out-Null
icacls $authFile /grant "SYSTEM:F" | Out-Null

Restart-Service sshd

Write-Host ""
Write-Host "Pronto. No GitHub → Settings → Secrets → Actions, cadastre:" -ForegroundColor Green
Write-Host "  HORSE_VM_HOST     = IP publico desta VM"
Write-Host "  HORSE_VM_USER     = Administrador  (ou o usuario admin que usa)"
Write-Host "  HORSE_VM_SSH_KEY  = conteudo da CHAVE PRIVADA correspondente"
Write-Host "  HORSE_VM_SSH_PORT = 22  (opcional)"
Write-Host ""
Write-Host "Teste do seu PC:"
Write-Host "  ssh -i caminho\da\chave_privada Administrador@IP_DA_VM"
