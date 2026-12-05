<p align="center">
  <img src="docs/icon.png" width="96" alt="">
</p>

<h1 align="center">MicPad</h1>

<p align="center">Soundboard para Windows 11 que toca sons direto no seu microfone, sem cabo virtual.</p>

![Janela do MicPad tocando um som](docs/screenshot.png)

O MicPad soma os sons ao microfone que você já usa. Discord, OBS, Teams e jogos continuam com
o mesmo microfone de sempre e recebem a sua voz com os sons, sem nenhum dispositivo virtual
para configurar.

## Recursos

- Toca no microfone de verdade: sem VB-Cable, sem microfone virtual
- Volume separado para quem te ouve (**No mic**) e para você (**No fone**)
- **Ouvir meu mic**: retorno da sua voz no fone
- Pastas, arrastar e soltar arquivos ou pastas inteiras (mp3, wav, m4a, aac, flac, wma, mp4, aiff; ogg e opus ainda não)
- Guarda uma cópia de cada som, então você pode apagar ou mover os originais
- Mostra se o efeito está ativo e se algum programa está usando o microfone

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

## Requisitos

- Windows 11 (x64)
- Permissão de administrador na instalação e para instalar o efeito no microfone

O .NET já vem dentro do instalador; não precisa instalar nada antes.

## Instalação

Rode o `MicPad-Setup-<versão>.exe` e aceite o pedido de administrador. Ele instala o MicPad em
`C:\Program Files\MicPad`, com atalho no Menu Iniciar (e, se você marcar, na Área de Trabalho).
O instalador não é assinado digitalmente, então o Windows SmartScreen pode avisar
("O Windows protegeu o computador"): clique em **Mais informações** > **Executar assim mesmo**.
O `SHA256SUMS.txt` ao lado do instalador serve para conferir o arquivo.

Ainda não há versão pronta para baixar; gere o instalador a partir do código (veja
[Compilar](#compilar)):

```powershell
git clone https://github.com/buddhadaiki/MicPad.git
cd MicPad
.\build.ps1 -Installer
.\install-app.ps1
```

O `install-app.ps1` roda o instalador mais novo de `release\` em modo silencioso e abre o
MicPad no fim (`-Desktop` cria também o atalho na Área de Trabalho; `-NoLaunch` não abre o app).

Para atualizar, rode o instalador da versão nova por cima. Se o efeito já estiver no microfone
e a versão nova trouxer outro efeito, o instalador oferece **Atualizar o efeito no microfone**
(o som do PC reinicia por alguns segundos; desmarque se estiver numa chamada). Uma instalação
antiga feita pelo `install-app.ps1` anterior (em `%LOCALAPPDATA%\Programs\MicPad`) é removida
sozinha, sem mexer no efeito nem nos seus sons.

Depois, no MicPad:

1. Escolha o microfone no topo da janela.
2. Clique em **Instalar no microfone** e aceite o pedido de administrador. O som do PC
   reinicia por alguns segundos.
3. Arraste seus sons para a janela.

## Uso

- Clique num som para tocar e clique de novo para parar. Um som novo interrompe o anterior.
- **Parar tudo** (ou **Esc**) para qualquer som.
- Botão direito numa pasta para renomear ou apagar. Num som: renomear, mover para outra pasta,
  mostrar no Explorer ou remover.
- Seus sons e configurações ficam em `%APPDATA%\MicPad` e são salvos automaticamente.

O ponto ao lado do status:

| Cor      | Significado                                                         |
|----------|---------------------------------------------------------------------|
| Verde    | Efeito ativo: algum programa está usando o microfone                |
| Cinza    | Efeito instalado, mas nenhum programa está usando o microfone agora |
| Vermelho | Efeito não instalado neste microfone                                |

Dicas:

- No Discord e programas parecidos, escolha o microfone pelo nome em vez de "Padrão". O
  "Padrão" pode usar o dispositivo de comunicação do Windows, que nem sempre é o mesmo.
- Use o **Ouvir meu mic** em vez da opção do Windows "Escutar este dispositivo". Com as duas
  ligadas você se ouve em dobro; o MicPad avisa quando a do Windows está ligada.

## Desinstalar

- **Configurações > Aplicativos > Aplicativos instalados > MicPad > Desinstalar** tira o
  efeito de todos os microfones, restaura a configuração original deles e remove o app, os
  atalhos e os logs (`C:\ProgramData\MicPad`). Seus sons em `%APPDATA%\MicPad` continuam
  guardados. Se não der para tirar o efeito, a desinstalação para e o MicPad continua
  instalado, para você poder tentar de novo.
- Para tirar só o efeito: menu **⋯** > **Remover efeito do microfone**. O MicPad restaura a
  configuração original do microfone.

## Solução de problemas

- **Status vermelho, "Efeito não instalado neste microfone"**: atualizar o driver do microfone
  pode apagar o registro do efeito; é só instalar de novo.
- **Status vermelho, "Efeito parado: o Windows está usando “Voice Clarity”"**: nas
  Configurações do Windows, em Sistema > Som > propriedades do microfone, a opção
  **Aprimoramentos de áudio** está num pacote de efeitos do Windows. Com ele, o Windows deixa
  de fora os efeitos do dispositivo, o MicPad entre eles, sem nenhum erro. O botão **Abrir
  configurações** leva até essa página; escolha **Efeitos Padrão do Dispositivo** e o MicPad
  volta na hora. O MicPad não muda essa opção por você.
- **O status pede "atualize o efeito" / "atualize para funcionar em navegadores"**: o efeito
  está no microfone do jeito que as versões 1.0.x instalavam (efeito de modo). Assim ele fica
  de fora dos programas que abrem o microfone em modo *raw*, que é o caso dos navegadores
  (WhatsApp Web, Meet, Discord no navegador) e de apps feitos com Electron. O botão
  **Atualizar efeito** instala de novo no microfone, na posição que entra em todos.
- **Um programa não recebe os sons**: programas que abrem o microfone em modo exclusivo pulam
  os efeitos do Windows. Confira também se o programa está usando o microfone certo.
- **O microfone parou de funcionar**: remova o efeito pelo menu **⋯** e confira os logs:
  - instalação do efeito: `C:\ProgramData\MicPad\install.log`
  - efeito: `C:\ProgramData\MicPad\apo\apo.log`
- **O instalador avisou que o efeito não foi atualizado**: o app novo foi instalado, mas o
  efeito no microfone ficou o antigo. Abra o MicPad e clique em **Atualizar efeito**; o motivo
  está em `C:\ProgramData\MicPad\install.log`.
- **A desinstalação parou dizendo que não conseguiu tirar o efeito**: nada foi removido. Abra o
  MicPad, use **⋯** > **Remover efeito do microfone** e desinstale de novo.
- **Log do instalador**: o instalador grava `Setup Log <data>.txt` e o desinstalador (também
  quando chamado pelas Configurações do Windows) grava `Uninstall Log <data>.txt`, os dois na
  pasta `%TEMP%`. Para escolher o arquivo: `MicPad-Setup-<versão>.exe /LOG="C:\caminho\setup.txt"`.
- **Instalação sem perguntas** (várias máquinas, scripts): `/SILENT` ou `/VERYSILENT`, mais
  `/SUPPRESSMSGBOXES` para não mostrar nem os avisos. `/MERGETASKS="desktopicon"` cria o atalho
  na Área de Trabalho; `/MERGETASKS="!updateeffect"` não atualiza o efeito. O desinstalador
  (`C:\Program Files\MicPad\unins000.exe`) aceita `/SILENT`, `/VERYSILENT` e `/SUPPRESSMSGBOXES`.
- **Outro soundboard que também usa efeito no microfone** (o Soundpad, por exemplo): os dois
  convivem, e a instalação não mexe nos efeitos dos outros programas.

## Compilar

Requisitos:

- .NET 8 SDK
- Visual Studio Build Tools com C++ (MSVC)
- Para gerar o instalador: [Inno Setup 6](https://jrsoftware.org/isinfo.php)
  (`winget install JRSoftware.InnoSetup`)

```powershell
.\build.ps1              # efeito + testes + app em dist\
.\build.ps1 -Installer   # o mesmo e, no fim, o instalador em release\
```

Compila o efeito (C++), roda os testes e publica o app em `dist\` (versão de desenvolvimento,
que usa o .NET 8 instalado). Se o Windows SDK instalado não tiver os headers necessários, o
script baixa uma vez o SDK oficial do NuGet (~200 MB) para `.tools\winsdk`.

Com `-Installer`, o `installer\build.ps1` publica o app self-contained (com o .NET embutido) em
`build\setup\app` e gera `release\MicPad-Setup-<versão>.exe` e `release\SHA256SUMS.txt`. A
versão vem de `<Version>` em `app\MicPad.csproj`; `-Version 1.2.3` usa outra. O instalador não é
assinado digitalmente.

### Testes

- `.\apo\build.ps1 -Test`: carrega a DLL do efeito como o Windows faz e testa formatos,
  mistura, ressampling, deriva de clock e criação por agregação COM.
- `dotnet run --project tests\MicPad.Tests -c Release`: testes do app (mixagem do fone e
  biblioteca de cópias).
- `.\tools\test-real-mic.ps1`: teste no microfone real, com o efeito instalado. Ele toca um
  bipe no microfone, então não use durante uma chamada.
- `.\tools\apo-status.ps1`: mostra os efeitos instalados no microfone e o fim do log do
  efeito; como administrador, mostra também se o `audiodg.exe` carregou a DLL.

### Detalhes técnicos

- O efeito é registrado como **efeito de endpoint** (EFX): uma instância para o microfone,
  antes de o Windows separar o áudio por modo, então ele entra em todo stream, inclusive em
  modo *raw* (o que o Chromium usa). As versões 1.0.x registravam como efeito de modo (MFX),
  que o Windows não cria para streams *raw*; a instalação tira o MicPad dessa lista.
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

### Estrutura

```
apo/              efeito de áudio (C++) e seus testes
app/              MicPad (C#, WPF, NAudio)
tests/            testes do app
tools/            MicProbe, teste no microfone real, diagnóstico, gerador do ícone
installer/        instalador (Inno Setup: MicPad.iss e o build.ps1 que gera o Setup)
docs/             imagens do README
build.ps1         compila e testa tudo (-Installer gera também o instalador)
install-app.ps1   instala no PC com o instalador gerado (atalho de desenvolvimento)
```
