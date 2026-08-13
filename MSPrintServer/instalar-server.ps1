# Instalador do MSPrintServer no SERVIDOR fiscal.
# Servico Windows headless, com auto-restart. Porta 3011 (paralela a 3001 do MSServer atual).
# Os dois convivem durante a migracao.
#
# Uso (PowerShell como Administrador, na pasta do MSPrintServer.exe):
#   .\instalar-server.ps1

$ErrorActionPreference = "Stop"
$nome = "MSPrintServer"
$dir  = $PSScriptRoot
$exe  = Join-Path $dir "MSPrintServer.exe"

if (-not (Test-Path $exe)) { Write-Host "ERRO: MSPrintServer.exe nao encontrado nesta pasta." -ForegroundColor Red; exit 1 }

if (Get-Service $nome -ErrorAction SilentlyContinue) {
    Write-Host "Removendo instalacao anterior..."
    Stop-Service $nome -Force -ErrorAction SilentlyContinue
    sc.exe delete $nome | Out-Null
    Start-Sleep -Seconds 2
}

New-Service -Name $nome -BinaryPathName "`"$exe`"" -DisplayName "MSPrint Server (roteador de cupons)" `
    -Description "Roteia cupons NFC-e para os terminais pela chave da NF-e. Fila em disco." `
    -StartupType Automatic | Out-Null

# Auto-restart: reinicia em 5s nas 3 primeiras falhas; zera apos 1 dia
sc.exe failure $nome reset= 86400 actions= restart/5000/restart/5000/restart/5000 | Out-Null

Start-Service $nome
Start-Sleep -Seconds 2
$s = Get-Service $nome
Write-Host ""
Write-Host "MSPrintServer instalado: $($s.Status) / $($s.StartType)" -ForegroundColor Green
Write-Host "Config:  $dir\MSPrintServer.ini"
Write-Host "Entrada: C:\MaisSistem\MSPrint\Entrada  (aponte o emissor para ca quando migrar)"
Write-Host "Status:  C:\MaisSistem\MSPrint\Diag\status.json  (estado ao vivo)"
Write-Host "Porta:   veja o .ini. Padrao 3011 (paralela; a 3001 do MSServer atual continua intocada)."
