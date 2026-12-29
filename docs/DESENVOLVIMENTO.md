# MicPad: guia técnico

Este documento é para quem quer compilar, testar ou entender o MicPad por dentro. Para usar o
app, veja o [README](../README.md).

## Como funciona

O MicPad instala um efeito de áudio do Windows (APO) no microfone escolhido. O Windows roda
esse efeito dentro do próprio motor de áudio (`audiodg.exe`), e ele mistura os sons na sua voz
antes de qualquer programa receber o áudio.

```
MicPad.exe ──(memória compartilhada)──► efeito dentro do audiodg.exe
                                             │ voz + sons
microfone ───────────────────────────────────┴──► Discord, OBS, jogos…
```

Com o MicPad fechado, o efeito deixa a voz passar sem alteração.

- O efeito é registrado como **efeito de endpoint** (EFX): uma instância para o microfone,
  antes de o Windows separar o áudio por modo, então ele entra em todo stream, inclusive em
  modo *raw* (o que o Chromium usa). As versões 1.0.x registravam como efeito de modo (MFX),
  que o Windows não cria para streams *raw*. O "Instalar/Atualizar efeito" do app tira o
  MicPad dessa lista; a tarefa do Setup só troca a DLL e não muda a posição.
- O **Ouvir meu mic** também lê em modo *raw*, então os sons já vêm nele: com o retorno
  ligado, a cópia que iria direto para o fone fica muda, para você não ouvir cada som duas
  vezes (o volume **No fone** deixa de valer para os sons).
- App e efeito conversam por um anel em memória compartilhada (`Global\MicPadMixV1`,
  48 kHz estéreo). O efeito converte para a taxa do microfone e corrige a deriva de clock
  entre os dois.
- A instalação guarda os valores originais do registro do microfone em
  `HKLM\SOFTWARE\MicPad\Backup` e os restaura ao remover.
- A DLL do efeito não é assinada digitalmente. O Windows 11 carrega efeitos registrados assim,
  mas políticas corporativas mais rígidas podem bloquear.
- `MICPAD_DATA_DIR` aponta a biblioteca para outra pasta (testes ou uso portátil).

## Compilar

Requisitos:

- .NET 8 SDK
- Visual Studio Build Tools com C++ (MSVC)
- Para gerar o instalador: [Inno Setup 6](https://jrsoftware.org/isinfo.php)
  (`winget install JRSoftware.InnoSetup`)

```powershell
git clone https://github.com/buddhadaiki/MicPad.git
cd MicPad
.\build.ps1              # efeito + testes + app em dist\
.\build.ps1 -Installer   # o mesmo e, no fim, o instalador em release\
.\install-app.ps1        # instala no PC com o instalador mais novo de release\
```

O `build.ps1` compila o efeito (C++), roda os testes e publica o app em `dist\` (versão de
desenvolvimento, que usa o .NET 8 instalado). Se o Windows SDK instalado não tiver os headers
necessários, o script baixa uma vez o SDK oficial do NuGet (~200 MB) para `.tools\winsdk`.

Com `-Installer`, o `installer\build.ps1` publica o app self-contained (com o .NET embutido) em
`build\setup\app` e gera `release\MicPad-Setup-<versão>.exe` e `release\SHA256SUMS.txt`. A
versão vem de `<Version>` em `app\MicPad.csproj`; `-Version 1.2.3` usa outra. O instalador não é
assinado digitalmente.

O `install-app.ps1` roda o instalador mais novo de `release\` em modo silencioso e abre o
MicPad no fim (`-Desktop` cria também o atalho na Área de Trabalho; `-NoLaunch` não abre o app).

## Testes

- `.\apo\build.ps1 -Test`: carrega a DLL do efeito como o Windows faz e testa formatos,
  mistura, ressampling, deriva de clock e criação por agregação COM.
- `dotnet run --project tests\MicPad.Tests -c Release`: testes do app (mixagem do fone,
  decodificação dos formatos, instalador no registro e biblioteca de cópias).
- `.\tools\test-real-mic.ps1`: teste no microfone real, com o efeito instalado. Ele toca um
  bipe no microfone, então não use durante uma chamada.
- `.\tools\apo-status.ps1`: mostra os efeitos instalados no microfone e o fim do log do
  efeito; como administrador, mostra também se o `audiodg.exe` carregou a DLL.

## Instalador

- Instala por máquina em `C:\Program Files\MicPad`, com o .NET embutido, e pede administrador.
- Para atualizar, rode o instalador da versão nova por cima. Se o efeito já estiver no
  microfone e a versão nova trouxer outro efeito, a tarefa **Atualizar o efeito no microfone**
  troca a DLL (o som do PC reinicia por alguns segundos). O instalador recusa instalar uma
  versão mais antiga por cima de uma mais nova.
- Uma instalação antiga por usuário (em `%LOCALAPPDATA%\Programs\MicPad`) é removida sozinha,
  sem mexer no efeito nem nos sons.
- A desinstalação tira o efeito de todos os microfones e **para** se não conseguir, para nunca
  deixar o efeito no microfone sem ferramenta para tirar. Ela apaga `C:\ProgramData\MicPad`
  (inclusive `install.log` e `apo.log`) e mantém os sons em `%APPDATA%\MicPad`.
- Logs: o instalador grava `Setup Log <data>.txt` e o desinstalador grava
  `Uninstall Log <data>.txt`, os dois em `%TEMP%`. Para escolher o arquivo:
  `MicPad-Setup-<versão>.exe /LOG="C:\caminho\setup.txt"`. A instalação do efeito grava em
  `C:\ProgramData\MicPad\install.log`, e o efeito em `C:\ProgramData\MicPad\apo\apo.log`.
- Instalação sem perguntas (várias máquinas, scripts): `/SILENT` ou `/VERYSILENT`, mais
  `/SUPPRESSMSGBOXES` para não mostrar nem os avisos. `/MERGETASKS="desktopicon"` cria o atalho
  na Área de Trabalho; `/MERGETASKS="!updateeffect"` não atualiza o efeito. O desinstalador
  (`C:\Program Files\MicPad\unins000.exe`) aceita `/SILENT`, `/VERYSILENT` e `/SUPPRESSMSGBOXES`.

## Estrutura

```
apo/              efeito de áudio (C++) e seus testes
app/              MicPad (C#, WPF, NAudio)
tests/            testes do app
tools/            MicProbe, teste no microfone real, diagnóstico, gerador do ícone
installer/        instalador (Inno Setup: MicPad.iss e o build.ps1 que gera o Setup)
docs/             ajuda, este guia, logo (SVG) e imagens do README
build.ps1         compila e testa tudo (-Installer gera também o instalador)
install-app.ps1   instala no PC com o instalador gerado (atalho de desenvolvimento)
```
