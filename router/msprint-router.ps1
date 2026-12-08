# msprint-router.ps1 - v1.2.0 (2026-09-16)
# Virada GRADUAL do emissor para o MSPrint novo, SEM derrubar quem nao migrou.
# Para cada cupom novo em NFe\Printer cujo CNPJ esteja na lista de MIGRADAS, COPIA para a
# Entrada do MSPrintServer novo (3011). Nao mexe no MSServer antigo (3001) nem no emissor.
# Nao deleta o original. Idempotente (nao recopia). Copy = nunca perde cupom fiscal.
#
# v1.1.0: AUTO-MIGRACAO. Todo CNPJ cujo terminal ja se REGISTROU no MSPrintServer
# (agente novo instalado) entra sozinho no migradas.txt. Motivo: em 16/08 o cliente
# 10531171000109 ficou com o agente novo conectado e verde mas SEM imprimir nada por 1 dia,
# so porque ninguem lembrou de adicionar o CNPJ na lista na mao.
#
# v1.2.0 (16/09, Frango Assado 15200879000192):
#  1) LATENCIA: a tarefa roda 1x por minuto e o script saia na hora -> cupom esperava ate ~60s
#     so para sair do emissor (medido: 13:58:13 gerado -> 13:59:01 roteado). Agora cada execucao
#     fica em LACO por ~55s varrendo a cada 2s. A tarefa (IgnoreNew) emenda a proxima execucao,
#     entao o roteamento fica praticamente continuo: cupom sai em ~3-5s.
#  2) REIMPRESSAO: o emissor grava a reimpressao SEMPRE com o mesmo nome (<chave>_80mm_0.pdf),
#     sobrescrevendo. O routed.txt guardava so o NOME -> da 2a reimpressao em diante (e a 1a de
#     cupom anterior a migracao) nada saia. Agora a chave de controle e NOME|DATA-DE-GRAVACAO:
#     arquivo regravado = impressao nova.
param(
  [int]$DuracaoSeg = 55,   # quanto tempo esta execucao fica em laco (a tarefa roda a cada 1 min)
  [int]$IntervaloSeg = 2,  # pausa entre varreduras
  # caminhos parametrizados so para o teste em sandbox; em producao valem os padroes
  [string]$SRC    = "C:\inetpub\EmissorFiscal\NFe\Printer",   # onde o emissor grava
  [string]$MSP    = "C:\MaisSistem\MSPrint"                    # raiz do MSPrintServer
)
$ErrorActionPreference = "SilentlyContinue"

$DEST     = Join-Path $MSP "Entrada"                  # onde o MSPrintServer novo le
$BASE     = Join-Path $MSP "router"
$FILA     = Join-Path $MSP "Fila"                     # 1 pasta por terminal registrado: CNPJ_modelo_serie
$STATUS   = Join-Path $MSP "Diag\status.json"         # terminais conectados agora
$WHITE    = Join-Path $BASE "migradas.txt"           # 1 CNPJ (14 digitos) por linha
$STATE    = Join-Path $BASE "routed.txt"             # "nome|ticks" ja roteados (linha so com nome = legado v1.1)
$LOG      = Join-Path $BASE "router.log"
$MIN_AGE  = 3                                         # so copia arquivo parado ha >=3s (emissor terminou)

New-Item -ItemType Directory -Path $BASE -Force | Out-Null
New-Item -ItemType Directory -Path $DEST -Force | Out-Null
if (-not (Test-Path $STATE)) { New-Item -ItemType File -Path $STATE -Force | Out-Null }
if (-not (Test-Path $WHITE)) { New-Item -ItemType File -Path $WHITE -Force | Out-Null }

function Get-Migradas {
  # lista de CNPJs migrados (ignora linhas vazias/comentario)
  return @(Get-Content $WHITE | ForEach-Object { $_.Trim() } | Where-Object { $_ -match '^\d{14}$' })
}

function Log([string]$msg) {
  Add-Content $LOG ("{0}  {1}" -f (Get-Date).ToString("yyyy-MM-dd HH:mm:ss"), $msg)
}

# Chave de controle: nome + data de gravacao (regravou = impressao nova, ex.: reimpressao)
function Chave($arq) { return "{0}|{1}" -f $arq.Name, $arq.LastWriteTimeUtc.Ticks }

# ---------------------------------------------------------------------------
# ESTADO (carregado 1x por execucao; novas entradas sao gravadas e somadas em memoria)
# ---------------------------------------------------------------------------
$ja = @{}       # "nome|ticks" ja roteados
$legado = @{}   # nomes da v1.1 (sem ticks)
Get-Content $STATE | ForEach-Object {
  $l = $_.Trim()
  if (-not $l) { return }
  if ($l.Contains('|')) { $ja[$l] = 1 } else { $legado[$l] = 1 }
}
$inicio = Get-Date

function Marcar([string]$chave) {
  $script:ja[$chave] = 1
  Add-Content $STATE $chave
}

# Converte o legado UMA VEZ (1a execucao da v1.2.0): arquivo que ja estava na pasta com nome
# roteado pela v1.1 conta como impresso (nao reimprime nada velho ao trocar de versao).
# O marcador impede converter de novo -> reimpressao gravada entre duas execucoes nao se perde.
$MARCADOR = Join-Path $BASE "routed.v2"
if (-not (Test-Path $MARCADOR)) {
  $convertidos = 0
  Get-ChildItem $SRC -Filter *.pdf -File | ForEach-Object {
    if ($legado.ContainsKey($_.Name) -and -not $ja.ContainsKey((Chave $_))) { Marcar (Chave $_); $convertidos++ }
  }
  Set-Content $MARCADOR ("v1.2.0 convertido em {0}" -f $inicio.ToString("yyyy-MM-dd HH:mm:ss"))
  Log ("v1.2.0: estado legado convertido ({0} arquivo(s) marcados como ja impressos)" -f $convertidos)
}

$migradas = Get-Migradas

# ---------------------------------------------------------------------------
# AUTO-MIGRACAO (v1.1.0): quem tem agente novo registrado entra na lista sozinho
# ---------------------------------------------------------------------------
function AutoMigrar {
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

  $novosCnpj = @($comAgente | Sort-Object -Unique | Where-Object { $script:migradas -notcontains $_ })
  foreach ($cnpj in $novosCnpj) {
    # ANTES de migrar, marca como "ja roteado" todo cupom ANTIGO desse CNPJ que esta parado na
    # pasta do emissor -> evita enxurrada de reimpressao de cupom velho no primeiro minuto.
    $antigos = @(Get-ChildItem $SRC -Filter *.pdf -File |
      Where-Object { $_.Name -match '(\d{44})' -and $Matches[1].Substring(6,14) -eq $cnpj -and -not $script:ja.ContainsKey((Chave $_)) })
    $antigos | ForEach-Object { Marcar (Chave $_) }

    Add-Content $WHITE $cnpj
    Log ("AUTO-MIGRADO cnpj={0} (agente novo registrado; {1} cupom(ns) antigo(s) ignorado(s))" -f $cnpj, $antigos.Count)
  }
  if ($novosCnpj.Count -gt 0) { $script:migradas = Get-Migradas }
}

# ---------------------------------------------------------------------------
# ROTEAMENTO
# ---------------------------------------------------------------------------
function Rotear {
  if ($script:migradas.Count -eq 0) { return }  # ninguem migrado ainda -> nao faz nada
  $agora = Get-Date
  Get-ChildItem $SRC -Filter *.pdf -File | ForEach-Object {
    $nome = $_.Name
    $chave = Chave $_
    if ($script:ja.ContainsKey($chave)) { return }                         # ja roteado (esta versao do arquivo)
    if (($agora - $_.LastWriteTime).TotalSeconds -lt $MIN_AGE) { return }  # ainda gravando
    if ($nome -notmatch '(\d{44})') { return }                             # sem chave -> ignora
    $cnpj = $Matches[1].Substring(6,14)
    if ($script:migradas -notcontains $cnpj) { return }                   # loja nao migrada -> deixa pro antigo
    try {
      Copy-Item $_.FullName (Join-Path $DEST $nome) -Force -ErrorAction Stop
      Marcar $chave
      $atraso = [int]($agora - $_.LastWriteTime).TotalSeconds
      Log ("ROTEADO cnpj={0}  {1}  (gerado ha {2}s)" -f $cnpj, $nome, $atraso)
    } catch {
      Log ("ERRO {0}: {1}" -f $nome, $_.Exception.Message)
    }
  }
}

# ---------------------------------------------------------------------------
# LACO: varre a cada $IntervaloSeg ate completar $DuracaoSeg (a tarefa emenda a proxima execucao)
# ---------------------------------------------------------------------------
$fim = $inicio.AddSeconds($DuracaoSeg)
$ultimaAuto = [datetime]::MinValue
do {
  # auto-migracao a cada 20s basta (terminal novo nao tem pressa); roteamento a cada volta
  if (((Get-Date) - $ultimaAuto).TotalSeconds -ge 20) { AutoMigrar; $ultimaAuto = Get-Date }
  Rotear
  if ((Get-Date) -ge $fim) { break }
  Start-Sleep -Seconds $IntervaloSeg
} while ((Get-Date) -lt $fim)
