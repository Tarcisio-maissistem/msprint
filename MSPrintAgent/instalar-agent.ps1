# Instalador do MSPrintAgent no TERMINAL.
#
# O agente imprime na TERMICA, e impressora USB so e acessivel pela SESSAO DO
# USUARIO logado. Por isso roda como TAREFA AGENDADA "no logon" (sessao do usuario),
# NAO como servico de sistema (Sessao 0, que ve a impressora mas nao imprime).
#
# Uso (PowerShell como Administrador, na pasta do MSPrintAgent.exe):
#   .\instalar-agent.ps1

$ErrorActionPreference = "Stop"
$nome = "MSPrintAgent"
$dir  = $PSScriptRoot
$exe  = Join-Path $dir "MSPrintAgent.exe"
$ini  = Join-Path $dir "MSClient.ini"
$usuario = "$env:USERDOMAIN\$env:USERNAME"

if (-not (Test-Path $exe)) { Write-Host "ERRO: MSPrintAgent.exe nao encontrado." -ForegroundColor Red; exit 1 }

# .ini de exemplo se nao existir (sem here-string: array de linhas)
if (-not (Test-Path $ini)) {
    $linhas = @(
        "[Configuracoes]",
        "ipServidor = fiscal.maissistem.com.br",
        "port       = 3011",
        "cnpj       = ",
        "serie      = ",
        "modelo     = 65",
        "impressora = ",
        "margemTopo = 0",
        "margemEsq  = 0"
    )
    Set-Content -Path $ini -Value $linhas -Encoding UTF8
    Write-Host "MSClient.ini criado -- preencha cnpj e serie." -ForegroundColor Yellow
}

# Remove instalacoes anteriores (servico antigo E tarefa antiga)
if (Get-Service $nome -ErrorAction SilentlyContinue) {
    Write-Host "Removendo servico antigo..."
    Stop-Service $nome -Force -ErrorAction SilentlyContinue
    sc.exe delete $nome | Out-Null
    Start-Sleep -Seconds 2
}
if (Get-ScheduledTask -TaskName $nome -ErrorAction SilentlyContinue) {
    Unregister-ScheduledTask -TaskName $nome -Confirm:$false
}

# Tarefa: roda no LOGON do usuario, NA SESSAO DELE (acesso a impressora),
# reinicia sozinha se cair, e nunca expira.
$acao    = New-ScheduledTaskAction -Execute $exe -WorkingDirectory $dir
$gatilho = New-ScheduledTaskTrigger -AtLogOn -User $usuario
$princ   = New-ScheduledTaskPrincipal -UserId $usuario -LogonType Interactive -RunLevel Limited
$cfg     = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew

Register-ScheduledTask -TaskName $nome -Action $acao -Trigger $gatilho -Principal $princ -Settings $cfg -Description "MSPrint Agent - imprime cupons NFC-e na termica do terminal." | Out-Null

Start-ScheduledTask -TaskName $nome
Start-Sleep -Seconds 2

Write-Host ""
Write-Host "MSPrintAgent instalado como tarefa de logon (sessao do usuario $usuario)." -ForegroundColor Green
Write-Host "Config: $ini"
Write-Host "Sobe sozinho a cada login e reinicia se cair. Imprime na termica normalmente."
