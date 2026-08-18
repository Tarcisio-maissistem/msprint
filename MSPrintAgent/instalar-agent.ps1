# Instalador do MSPrintAgent no TERMINAL (v1.3.1).
#
# O agente imprime na TERMICA, e impressora USB so e acessivel pela SESSAO DO
# USUARIO logado. Por isso roda como TAREFA AGENDADA "no logon" (sessao do usuario),
# NAO como servico de sistema (Sessao 0, que ve a impressora mas nao imprime).
#
# v1.3.1: o REGISTRO da tarefa nao e mais feito aqui com os cmdlets New-ScheduledTask*
# (falhavam com "New-ScheduledTaskTrigger : nao e possivel localizar um parametro
# posicional que aceite o argumento ..."). Quem registra e o proprio exe, via XML +
# schtasks: um caminho unico, igual ao do instalador com janela.
#
# Uso (PowerShell como Administrador, na pasta do exe):
#   .\instalar-agent.ps1

$ErrorActionPreference = "Stop"
$nome = "MSPrintAgent"
$dir  = $PSScriptRoot
$ini  = "C:\MaisSistem\MSPrint\MSClient.ini"   # o programa mora SEMPRE aqui (regra do dono 17/08)
New-Item -ItemType Directory -Path "C:\MaisSistem\MSPrint" -Force | Out-Null
# COMPUTERNAME, nao USERDOMAIN: fora de dominio o USERDOMAIN vira "WORKGROUP" e a mensagem
# final mostrava "WORKGROUP\usuario", que nao e o usuario que a tarefa usa (visto no teste 13/08)
$usuario = "$env:COMPUTERNAME\$env:USERNAME"

# exe: nome novo (MSPrint.exe) ou o antigo, se a pasta ainda for de uma versao velha
$exe = @("MSPrint.exe", "MSPrintAgent.exe") |
    ForEach-Object { Join-Path $dir $_ } |
    Where-Object { Test-Path $_ } |
    Select-Object -First 1
if (-not $exe) { Write-Host "ERRO: MSPrint.exe nao encontrado nesta pasta." -ForegroundColor Red; exit 1 }

# precisa de admin para mexer em tarefa agendada
$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) { Write-Host "ERRO: abra o PowerShell como Administrador." -ForegroundColor Red; exit 1 }

# .ini de exemplo se nao existir (sem here-string: array de linhas)
if (-not (Test-Path $ini)) {
    $linhas = @(
        "[Configuracoes]",
        "ipServidor = fiscal.maissistem.com.br",
        "port       = 3011",
        "cnpj       = ",
        "serie      = 001",   # caixa 1 e o padrao
        "modelo     = 65",
        "impressora = ",
        "margemTopo = 0",
        "margemEsq  = 0"
    )
    Set-Content -Path $ini -Value $linhas -Encoding UTF8
    Write-Host "MSClient.ini criado -- preencha o cnpj (serie ja vem 001)." -ForegroundColor Yellow
}

# Remove o servico antigo, se a maquina veio da versao que instalava servico
if (Get-Service $nome -ErrorAction SilentlyContinue) {
    Write-Host "Removendo servico antigo..."
    Stop-Service $nome -Force -ErrorAction SilentlyContinue
    sc.exe delete $nome | Out-Null
    Start-Sleep -Seconds 2
}

# Registra a tarefa de logon e sobe o agente (o exe monta o XML e chama o schtasks).
# Start-Process -Wait porque o exe e GUI (WinExe): com "&" o PowerShell nao esperaria o fim.
$p = Start-Process -FilePath $exe -ArgumentList "--registrar" -Wait -PassThru -WindowStyle Hidden
if ($p.ExitCode -ne 0) {
    Write-Host "ERRO: falha ao registrar a tarefa. Rode 'schtasks /Query /TN $nome' para ver o estado." -ForegroundColor Red
    exit 1
}

Write-Host ""
Write-Host "MSPrintAgent instalado em C:\MaisSistem\MSPrint como tarefa de logon (usuario $usuario)." -ForegroundColor Green
Write-Host "Config: $ini"
Write-Host "Sobe sozinho a cada login e reinicia se cair. Imprime na termica normalmente."
