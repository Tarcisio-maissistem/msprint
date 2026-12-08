# MSPrint — impressão de cupom fiscal (NFC-e) por terminal

Reescrita em **.NET 8** do antigo MSServer/MSClient (Delphi/Indy) da Mais Sistem. Sistema de
impressão do servidor fiscal: o emissor gera o PDF do cupom, o **servidor** roteia pela chave da
NF-e e o **agente** (no terminal) imprime na térmica. Windows-only. Versão atual: **1.6.0** (router 1.2.0).

## Componentes
- **MSPrintServer/** — serviço Windows (porta **3011**). Vigia a pasta de Entrada, lê a chave de
  44 dígitos do nome do PDF, roteia pela **trinca** `CNPJ|modelo|série` (fila em disco, sem banco),
  entrega ao terminal certo (regra "um cupom, um terminal") e trata OK/FALHA + reenvio.
- **MSPrintAgent/** — **instalador ÚNICO + agente** (um só `MSPrint.exe`, self-contained). 3 modos:
  - sem argumento → janela do instalador (CNPJ + série + impressora + "Imprimir teste" + "Instalar");
  - `--agent` → agente em segundo plano com ícone na bandeja (verde=conectado) e escala de impressão;
  - `--registrar` → registra a tarefa de logon (uso interno, elevado).
  Instalar grava `MSClient.ini`, cria atalhos NF-e/PDV na área de trabalho e sobe o agente.
- **MSPrintConfig/** — ⚠️ **LEGADO**: app de configuração standalone, **superado** pelo `FormConfig.cs`
  embutido no MSPrintAgent (instalador único). Mantido só como referência; não é mais buildado.

## Build
Windows com .NET 8 SDK: `pwsh ./build.ps1` (ver `COMO-COMPILAR.md`). O agente/instalador é
`dotnet publish MSPrintAgent -c Release -r win-x64 --self-contained` → `MSPrint.exe` (~175 MB, .NET embutido).

## Deploy (12/08/2026)
- **Servidor**: MSPrintServer instalado no servidor fiscal (VPN 10.8.0.8) como serviço, porta 3011.
- **Terminais/pilotos**: dev do Tarcísio (G250) e Caribe (impressora CAIXA, pela internet
  `fiscal.maissistem.com.br:3011`).
- **Pendente**: virada real do emissor (apontar a saída de `NFe\Printer`/3001 para
  `C:\MaisSistem\MSPrint\Entrada`) — mudança em produção fiscal, só com OK do dono.

Detalhes de operação e incidentes: memória `ponte-wireguard-servidor-fiscal`.
