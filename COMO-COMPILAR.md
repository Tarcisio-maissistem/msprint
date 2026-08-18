# MSPrint — como compilar (na sua máquina de dev)

Dois serviços Windows em .NET 8 que substituem o MSServer/MSClient antigos.
Este pacote tem só o **código-fonte**. Você compila aqui e gera os dois `.exe`.

## 1. Instalar o .NET 8 SDK (uma vez)

Baixe e instale o **.NET 8 SDK** (não é o Runtime — é o SDK, que compila):
https://dotnet.microsoft.com/download/dotnet/8.0

Confirme no PowerShell:
```
dotnet --version
```
Deve mostrar algo como `8.0.xxx`.

## 2. Compilar os dois

Na pasta onde está este arquivo, no PowerShell:
```
.\build.ps1
```

Isso gera:
```
publish\MSPrintServer\MSPrintServer.exe   → vai pro servidor fiscal
publish\MSPrintAgent\MSPrintAgent.exe     → vai pra cada terminal
```
Cada `.exe` é **autocontido** (o .NET vai embutido) — no servidor e nos terminais
NÃO precisa instalar nada, é só copiar o `.exe`.

## 3. Se der erro de compilação

É esperado na primeira vez — me manda a mensagem de erro **inteira** que eu corrijo.
O ponto mais provável de precisar ajuste é a **impressão** (`MSPrintAgent\MotorImpressao.cs`),
que usa o pacote `PDFtoImage` (PDFium embutido; desde a 1.5.2 — antes era o `PDFtoPrinter`,
um exe externo que abria diálogo e travava). Se a versão não resolver, troque no
`MSPrintAgent.csproj` a linha do PDFtoImage para a versão mais nova que o NuGet listar.

## 4. Testar (depois de compilar)

### Servidor (numa máquina de teste, ou o próprio servidor na porta paralela 3011)
```
publish\MSPrintServer\  →  .\instalar-server.ps1   (como Administrador)
```
Cria as pastas em `C:\MaisSistem\MSPrint\`. Jogue um PDF de cupom real (com a chave
de 44 dígitos no nome) em `C:\MaisSistem\MSPrint\Entrada\`.

### Terminal (máquina de teste com a impressora)
1. Edite `publish\MSPrintAgent\MSClient.ini`: preencha `cnpj`, `serie`, `modelo`,
   e `ipServidor` = onde o servidor de teste está.
2. `.\instalar-agent.ps1` (como Administrador).
3. O cupom deve sair na impressora, e o `status.json` do servidor mostra o terminal online.

## Estrutura

```
MSPrint\
  build.ps1                  ← compila os dois
  COMO-COMPILAR.md           ← este arquivo
  MSPrintServer\             ← serviço do servidor (roteador + fila)
    *.cs, MSPrintServer.csproj, instalar-server.ps1, LEIA-ME.md
  MSPrintAgent\              ← serviço do terminal (recebe + imprime)
    *.cs, MSPrintAgent.csproj, instalar-agent.ps1, LEIA-ME.md
```

## Ainda falta (etapa 3)
- **MSPrintConfig** — app com janela pra escolher impressora, série e fazer impressão
  de teste. Ainda não foi escrito.
