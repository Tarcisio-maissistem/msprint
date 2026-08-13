# MSPrintAgent — serviço de impressão no terminal

Serviço Windows nativo que recebe cupons NFC-e do servidor fiscal e imprime na térmica.
Substitui o MSClient antigo. .NET 8, executável único autocontido — **instala sem runtime**.

## Como se identifica (a série é o endereço do terminal)

O terminal lê o `MSClient.ini` (mesmo formato de sempre) e se apresenta ao servidor com
`CNPJ + série + modelo`. A **série** é o que distingue um terminal do outro dentro da loja —
e é a mesma série que a chave da NF-e carrega. O servidor entrega a cada terminal só os
cupons cuja série bate. O terminal não escolhe nada: recebe pronto.

```ini
[Configuracoes]
ipServidor = fiscal.maissistem.com.br   ; nome, não IP → imune a troca de IP
port       = 3001
cnpj       = 29020267000122
serie      = 001                         ; ← a identidade deste terminal
modelo     = 65
impressora =                             ; vazio = impressora padrão do Windows
```

## Defesas embutidas (cada uma nasceu de um erro real de 11/08)

| # | Falha | Defesa no código |
|---|-------|------------------|
| F1 | serviço "sobe mas não funciona" | headless de verdade — `Program.cs` nunca abre janela |
| F2 | duas instâncias disputando | mutex global `MSPrintAgent_UnicaInstancia` — 2ª cópia sai |
| F3 | terminal cai e não volta | `ConexaoServidor` reconecta para sempre (1s→30s) + PING/PONG 15s |
| F6 | papel acabou / impressora offline | `Impressora` só confirma OK se o spool aceitou; senão FALHA → reenvio |

## Instalar

1. Copiar a pasta publicada (com `MSPrintAgent.exe`) para o terminal
2. PowerShell **como Administrador**: `.\instalar-agent.ps1`
3. Preencher `cnpj` e `serie` (pelo MSPrintConfig, quando pronto, ou no `.ini`)

O serviço sobe no boot e se recupera sozinho de falha (reinício automático do Windows).

## Compilar (na máquina de desenvolvimento, com .NET 8 SDK)

```
dotnet publish -c Release -r win-x64 --self-contained
```
Gera um único `MSPrintAgent.exe` — é só isso que vai pro terminal.

## Estado atual

- [x] Configuração (`AgentConfig`) — lê/grava o `.ini` no formato antigo, sem BOM
- [x] Protocolo (`Protocolo`) — OLA / CUPOM / OK / FALHA + PING/PONG
- [x] Impressão (`Impressora`) — PDFium embutido, confirma só se imprimiu
- [x] Conexão (`ConexaoServidor`) — reconexão infinita + heartbeat + leitor de stream
- [x] Serviço (`Program`) — Windows Service, instância única, headless
- [ ] Compilar e testar com um PDF real de cupom (precisa do .NET SDK)
- [ ] MSPrintServer (o outro lado) — próxima etapa
- [ ] MSPrintConfig (app de configuração com janela) — depois do piloto
