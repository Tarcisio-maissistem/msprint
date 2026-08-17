# msprint-router.ps1 - v1.1.0 (2026-08-16)
# Virada GRADUAL do emissor para o MSPrint novo, SEM derrubar quem nao migrou.
# Para cada cupom novo em NFe\Printer cujo CNPJ esteja na lista de MIGRADAS, COPIA para a
# Entrada do MSPrintServer novo (3011). Nao mexe no MSServer antigo (3001) nem no emissor.
# Nao deleta o original. Idempotente (nao recopia). Copy = nunca perde cupom fiscal.
#
# NOVO na v1.1.0: AUTO-MIGRACAO. Todo CNPJ cujo terminal ja se REGISTROU no MSPrintServer
# (agente novo instalado) entra sozinho no migradas.txt. Motivo: em 16/08 o cliente
# 10531171000109 ficou com o agente novo conectado e verde mas SEM imprimir nada por 1 dia,
# so porque ninguem lembrou de adicionar o CNPJ na lista na mao.
$ErrorActionPreference = "SilentlyContinue"

$SRC      = "C:\inetpub\EmissorFiscal\NFe\Printer"   # onde o emissor grava
$DEST     = "C:\MaisSistem\MSPrint\Entrada"          # onde o MSPrintServer novo le
$BASE     = "C:\MaisSistem\MSPrint\router"
$FILA     = "C:\MaisSistem\MSPrint\Fila"             # 1 pasta por terminal registrado: CNPJ_modelo_serie
$STATUS   = "C:\MaisSistem\MSPrint\Diag\status.json" # terminais conectados agora
$WHITE    = Join-Path $BASE "migradas.txt"           # 1 CNPJ (14 digitos) por linha
$STATE    = Join-Path $BASE "routed.txt"             # nomes ja roteados (nao recopia)
$LOG      = Join-Path $BASE "router.log"
$MIN_AGE  = 5                                         # so copia arquivo parado ha >=5s (emissor terminou)

New-Item -ItemType Directory -Path $BASE -Force | Out-Null
New-Item -ItemType Directory -Path $DEST -Force | Out-Null
if (-not (Test-Path $STATE)) { New-Item -ItemType File -Path $STATE -Force | Out-Null }
if (-not (Test-Path $WHITE)) { New-Item -ItemType File -Path $WHITE -Force | Out-Null }

function Get-Migradas {
  # lista de CNPJs migrados (ignora linhas vazias/comentario)
  return @(Get-Content $WHITE | ForEach-Object { $_.Trim() } | Where-Object { $_ -match '^\d{14}$' })
}

$migradas = Get-Migradas

# ---------------------------------------------------------------------------
# AUTO-MIGRACAO (v1.1.0): quem tem agente novo registrado entra na lista sozinho
# ---------------------------------------------------------------------------
$comAgente = @()
# (a) terminais que ja se registraram alguma vez -> pasta de fila CNPJ_modelo_serie
Get-ChildItem $FILA -Directory | ForEach-Object {
  if ($_.Name -match '^(\d{14})_\d+_\d+$') { $comAgente += $Matches[1] }
}
# (b) terminais conectados agora -> status.json (trinca "CNPJ|modelo|serie")
if (Test-Path $STATUS) {
  try {
    (Get-Content $STATUS -Raw | ConvertFrom-Json).terminais | ForEach-Object {
      if ($_.trinca -match '^(\d{14})\|') { $comAgente += $Matches[1] }
    }
  } catch { }
}

$novosCnpj = @($comAgente | Sort-Object -Unique | Where-Object { $migradas -notcontains $_ })
foreach ($cnpj in $novosCnpj) {
  # ANTES de migrar, marca como "ja roteado" todo cupom ANTIGO desse CNPJ que esta parado na
  # pasta do emissor -> evita enxurrada de reimpressao de cupom velho no primeiro minuto.
  $jaSemeado = @{}
  Get-Content $STATE | ForEach-Object { if ($_.Trim()) { $jaSemeado[$_.Trim()] = 1 } }
  $antigos = @(Get-ChildItem $SRC -Filter *.pdf -File |
    Where-Object { $_.Name -match '(\d{44})' -and $Matches[1].Substring(6,14) -eq $cnpj -and -not $jaSemeado.ContainsKey($_.Name) } |
    ForEach-Object { $_.Name })
  if ($antigos.Count -gt 0) { $antigos | Add-Content $STATE }

  Add-Content $WHITE $cnpj
  Add-Content $LOG ("{0}  AUTO-MIGRADO cnpj={1} (agente novo registrado; {2} cupom(ns) antigo(s) ignorado(s))" -f (Get-Date).ToString("yyyy-MM-dd HH:mm:ss"), $cnpj, $antigos.Count)
}
if ($novosCnpj.Count -gt 0) { $migradas = Get-Migradas }

if ($migradas.Count -eq 0) { return }  # ninguem migrado ainda -> nao faz nada

# ---------------------------------------------------------------------------
# ROTEAMENTO (inalterado desde a v1.0.0)
# ---------------------------------------------------------------------------
$ja = @{}
Get-Content $STATE | ForEach-Object { if ($_.Trim()) { $ja[$_.Trim()] = 1 } }

$agora = Get-Date
Get-ChildItem $SRC -Filter *.pdf -File | ForEach-Object {
  $nome = $_.Name
  if ($ja.ContainsKey($nome)) { return }                                  # ja roteado
  if (($agora - $_.LastWriteTime).TotalSeconds -lt $MIN_AGE) { return }   # ainda gravando
  if ($nome -notmatch '(\d{44})') { return }                             # sem chave -> ignora
  $cnpj = $Matches[1].Substring(6,14)
  if ($migradas -notcontains $cnpj) { return }                          # loja nao migrada -> deixa pro antigo
  try {
    Copy-Item $_.FullName (Join-Path $DEST $nome) -Force
    Add-Content $STATE $nome
    Add-Content $LOG ("{0}  ROTEADO cnpj={1}  {2}" -f $agora.ToString("yyyy-MM-dd HH:mm:ss"), $cnpj, $nome)
  } catch {
    Add-Content $LOG ("{0}  ERRO {1}: {2}" -f $agora.ToString("yyyy-MM-dd HH:mm:ss"), $nome, $_.Exception.Message)
  }
}
