# MSPrintServer — roteador de cupons no servidor

Serviço Windows nativo que substitui o MSServer. Vigia a pasta de cupons, lê a chave
da NF-e, roteia para o terminal certo e mantém a fila. .NET 8, executável único.

## Como roteia (sem cadastro de terminais)

Cada PDF chega com a chave de 44 dígitos no nome. O servidor extrai **CNPJ + modelo + série**
e entrega ao terminal que declarou a mesma trinca no `OLA`. A **série** é o endereço do
terminal — a mesma que a legislação obriga a ser única por ponto de emissão.

```
PDF na Entrada  ──►  lê a chave  ──►  Fila/<trinca>/  ──►  empurra ao terminal conectado
                                                      └─►  OK: move p/ Arquivo
                                                      └─►  FALHA: fica na fila, reenvia
```

## Pastas de trabalho (criadas sozinhas)

| Pasta | Papel |
|-------|-------|
| `C:\MaisSistem\MSPrint\Entrada` | onde os cupons chegam — **exclusiva** do MSPrint (defesa F4) |
| `...\Fila\<trinca>` | fila por terminal; sobrevive a reboot (F5) |
| `...\Arquivo\<trinca>` | cupons já impressos e confirmados |
| `...\Rejeitados` | arquivos sem chave válida (F7) — não travam a fila |
| `...\Diag\status.json` | **estado ao vivo**: terminais online, fila, última entrega |

## Defesas embutidas (cada uma nasceu de um erro real de 11/08)

| # | Falha | Onde no código |
|---|-------|----------------|
| F1 | "sobe mas não funciona" | `Program.cs` headless; saúde real está no `status.json` |
| F2 | duas instâncias | mutex `MSPrintServer_UnicaInstancia` |
| F4 | outro serviço rouba os PDFs | pasta de Entrada exclusiva, separada do EmissorFiscalSvc |
| F5 | reinício no expediente | fila em disco + varredura inicial no boot |
| F6 | papel acabou / offline | só arquiva no OK; FALHA mantém na fila e reenvia |
| F7 | PDF corrompido / sem chave | vai p/ Rejeitados com o motivo; fila segue |
| — | um cupom, um terminal | `RegistroTerminais`: conexão nova vence, antiga cai, vai ao log |

## Migração sem risco (porta paralela)

O serviço escuta na **3011**, não na 3001. O MSServer atual continua rodando intocado.
Você migra um terminal apontando o `.ini` dele para a 3011; se algo der errado, volta
trocando uma linha. O MSServer antigo só é desligado quando o último terminal sair dele.

## Instalar

1. Copiar a pasta publicada para o servidor
2. PowerShell **como Administrador**: `.\instalar-server.ps1`
3. Quando for migrar: apontar a saída do emissor para `C:\MaisSistem\MSPrint\Entrada`

## Compilar (máquina com .NET 8 SDK)

```
dotnet publish -c Release -r win-x64 --self-contained
```

## Estado

- [x] Chave NF-e (`ChaveNFe`) — extrai a trinca dos 44 dígitos
- [x] Config (`ServidorConfig`) — pastas, porta, tentativas
- [x] Fila em disco (`Fila`) — por terminal, com Arquivo e Rejeitados
- [x] Registro exclusivo (`RegistroTerminais`) — um cupom, um terminal
- [x] Sessão TCP (`TerminalSessao`) — OLA/CUPOM/OK/FALHA + heartbeat
- [x] Vigia da pasta (`VigiaPasta`) — FSW + varredura de segurança
- [x] Observabilidade (`StatusJson`) — status.json a cada 30s
- [x] Serviço (`Program`) — Windows Service, instância única, accept-loop
- [ ] Compilar e testar par Server+Agent com PDF real (precisa do .NET SDK)
- [ ] MSPrintConfig (app de configuração) — etapa 3
