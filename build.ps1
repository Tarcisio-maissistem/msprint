# Compila MSPrintServer e MSPrintAgent em executáveis únicos autocontidos.
# Rodar na sua máquina de desenvolvimento (Windows) com .NET 8 SDK instalado.
#
#   .\build.ps1
#
# Saída:
#   .\publish\MSPrintServer\MSPrintServer.exe   (vai pro servidor fiscal)
#   .\publish\MSPrintAgent\MSPrintAgent.exe     (vai pra cada terminal)

$ErrorActionPreference = "Stop"
$raiz = $PSScriptRoot
$saida = Join-Path $raiz "publish"

Write-Host "=== Verificando .NET SDK ===" -ForegroundColor Cyan
$sdk = (dotnet --version) 2>$null
if (-not $sdk) { Write-Host "ERRO: .NET SDK nao encontrado. Instale o .NET 8 SDK: https://dotnet.microsoft.com/download/dotnet/8.0" -ForegroundColor Red; exit 1 }
Write-Host "SDK: $sdk"

foreach ($proj in @("MSPrintServer","MSPrintAgent")) {
    Write-Host ""
    Write-Host "=== Compilando $proj ===" -ForegroundColor Cyan
    $csproj = Join-Path $raiz "$proj\$proj.csproj"
    $out = Join-Path $saida $proj
    dotnet publish $csproj -c Release -r win-x64 --self-contained -o $out
    if ($LASTEXITCODE -ne 0) { Write-Host "FALHA ao compilar $proj" -ForegroundColor Red; exit 1 }
    # O agente publica como MSPrint.exe (AssemblyName=MSPrint), nao MSPrintAgent.exe —
    # procurar pelo nome do projeto fazia o script terminar sem confirmar o binario.
    $nomeExe = if ($proj -eq "MSPrintAgent") { "MSPrint.exe" } else { "$proj.exe" }
    $exe = Join-Path $out $nomeExe
    if (Test-Path $exe) {
        $mb = [math]::Round((Get-Item $exe).Length/1MB,1)
        Write-Host "OK: $exe ($mb MB)" -ForegroundColor Green
    }
}

Write-Host ""
Write-Host "=== PRONTO ===" -ForegroundColor Green
Write-Host "Servidor: $saida\MSPrintServer\MSPrintServer.exe"
Write-Host "Terminal: $saida\MSPrintAgent\MSPrint.exe"
