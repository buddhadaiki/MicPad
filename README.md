# MicPad

<img src="docs/icon.png" width="96" alt="Ícone do MicPad">

Soundboard para Windows 11 que toca sons **direto no seu microfone**, sem VB-Audio
Virtual Cable e sem microfone virtual. Discord, Teams, OBS, jogos etc. continuam usando
o seu microfone de verdade; o MicPad só soma os sons nele.

## Por que não duplica a voz

Com cabo virtual, o som e a voz passam por dois dispositivos e alguém precisa juntar os
dois (e é aí que aparecem o eco, a voz dobrada e os travamentos). O MicPad faz como o
Soundpad: instala um **efeito de áudio do Windows (APO)** no seu microfone. O Windows
carrega esse efeito dentro do próprio motor de áudio (`audiodg.exe`), e ele soma os sons
na sua voz antes de qualquer programa receber o áudio.

O efeito entra como **efeito de modo** (MFX) nos modos *padrão*, *fala* e *comunicação*
(os que Discord, Teams, OBS e jogos usam). O modo *raw* fica de fora, e é dele que o
**Ouvir meu mic** lê a sua voz, por isso você não ouve os sons em dobro.

```
MicPad.exe ──(memória compartilhada, 48 kHz)──► MicPadApo.dll dentro do audiodg.exe
                                                     │  voz + sons
seu microfone ──────────────────────────────────────►┴──► Discord / OBS / jogo
```

Se o MicPad estiver fechado, o efeito deixa a voz passar intacta.

## Requisitos

- Windows 11 (build 22000 ou mais nova)
- [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) para rodar
- Para compilar: .NET 8 SDK e Visual Studio Build Tools com C++ (MSVC). Se o Windows SDK
  instalado não tiver os headers `shared`, o script baixa o SDK oficial do NuGet
  (~200 MB) para `.tools\winsdk`.

## Compilar

```powershell
.\build.ps1
```

Compila o efeito (C++), roda os testes (do efeito e do app) e publica o app em `dist\`.

## Instalar o app

```powershell
.\install-app.ps1
```

Copia o app de `dist\` para `%LOCALAPPDATA%\Programs\MicPad`, cria o atalho no Menu Iniciar
(é o que faz o MicPad aparecer na pesquisa do Windows), registra em **Configurações >
Aplicativos > Aplicativos instalados** e abre o MicPad. Não pede administrador. Rode de novo
depois de um `.\build.ps1` para atualizar. `-Desktop` também cria atalho na Área de
Trabalho.

Para desinstalar: Configurações > Aplicativos > Aplicativos instalados > MicPad >
**Desinstalar**. Ele tira o efeito do microfone (o Windows pede administrador), apaga o app e
os atalhos, e mantém seus sons em `%APPDATA%\MicPad`.

## Usar

1. Abra o MicPad pelo Menu Iniciar (ou `dist\MicPad.exe`).
2. Escolha o microfone no topo e clique em **Instalar no microfone**. O Windows pede
   permissão de administrador uma vez; o som do PC reinicia por alguns segundos.
3. Arraste arquivos de áudio (mp3, wav, m4a, flac, wma, ogg…) ou uma pasta inteira
   para a janela.
4. Clique num som para tocar; clique de novo para parar. Um som novo interrompe o
   anterior. **Esc** ou **Parar tudo** para tudo.

O ponto ao lado do status:

| Cor      | Significado                                                        |
|----------|--------------------------------------------------------------------|
| Verde    | Efeito ativo, com quantos programas estão ouvindo o microfone      |
| Cinza    | Efeito instalado, mas nenhum programa está usando o microfone agora |
| Vermelho | Efeito não instalado neste microfone (ou efeitos desativados)      |

- **No mic**: volume dos sons que os outros ouvem.
- **No fone**: volume dos sons que você ouve.
- **Ouvir meu mic**: retorno da sua voz no fone, com volume próprio. Ele lê o microfone em
  modo *raw* (antes dos efeitos), então você não ouve os sons duas vezes.
- Se a opção do Windows **Escutar este dispositivo** estiver ligada no microfone, o MicPad
  avisa na tela: ela também manda sua voz para o fone, e as duas juntas fazem você se ouvir
  em dobro. Use uma ou a outra.
- A lista de microfones marca qual é o **padrão do Windows**. Instale no mesmo microfone
  que o Discord/jogo usa. Cuidado com o "Padrão" do Discord: ele usa o dispositivo
  **padrão de comunicação** do Windows, que pode ser outro (por exemplo um "CABLE Output"
  que sobrou de outro soundboard). O mais seguro é escolher o microfone pelo nome nas
  configurações de voz do Discord.

Pastas: **+ Nova pasta**; botão direito para renomear ou apagar; arraste sons para outra
pasta. Botão direito num som: renomear, mover, mostrar no Explorer, remover.

O MicPad guarda **uma cópia** de cada som em `%APPDATA%\MicPad\sons`, então você pode
apagar ou mover os arquivos originais. Remover um som (ou apagar uma pasta) manda a cópia
dele para a Lixeira; os originais nunca são tocados. A lista de pastas e os volumes ficam
em `%APPDATA%\MicPad\library.json`, salvos sozinhos.

## Remover

Menu **⋯** → **Remover efeito do microfone**. O MicPad tira o efeito das listas de efeitos
do microfone (de stream, de modo e de endpoint, caso uma versão antiga tenha ficado em
outra), restaura as chaves originais (guardadas em `HKLM\SOFTWARE\MicPad\Backup`),
desregistra o efeito e apaga `C:\Program Files\MicPad\MicPadApo.dll`.

Se o microfone parar de funcionar depois de instalar, use essa opção primeiro.

Logs:

- Instalação: `C:\ProgramData\MicPad\install.log` (menu ⋯ → Abrir log de instalação).
- Efeito (escrito de dentro do `audiodg.exe`): `C:\ProgramData\MicPad\apo\apo.log`. Mostra
  quando o Windows cria o efeito, em que modo, o formato do microfone e se a memória
  compartilhada abriu. Fica pequeno: é limitado por processo e nunca escreve durante o
  processamento do áudio.

## Limitações

- A DLL não é assinada. O Windows 11 carrega efeitos de terceiros registrados assim, mas
  políticas corporativas mais rígidas podem bloquear.
- Programas que abrem o microfone em modo *raw* ou exclusivo pulam os efeitos do Windows,
  então nesses o som não entra. Discord, Teams, Zoom, OBS e a maioria dos jogos usam o
  modo normal.
- Atualizar ou reinstalar o driver do microfone pode apagar o registro do efeito. O status
  fica vermelho; é só instalar de novo.
- Convive com outros soundboards que usam efeito no microfone: a instalação não mexe nos
  efeitos dos outros. Se dois soundboards estiverem tocando ao mesmo tempo, os dois sons
  entram.

## Testes

- `.\apo\build.ps1 -Test`: carrega `MicPadApo.dll` como o Windows faz (fábrica COM),
  passa áudio sintético e confere formatos, mistura de um tom de 1 kHz num mic 44,1 kHz
  mono, deriva de clock de ±0,1% por 60 s, entrada silenciosa, ganho, corte em ±1 e
  liberação. Também cria o efeito como **agregado COM** (é assim que o `audiodg.exe` cria
  APOs; sem isso o Windows carrega a DLL mas nunca cria o efeito, que foi o defeito da
  primeira versão) e confere que instâncias de *descoberta* (`InitializeForDiscoveryOnly`)
  não abrem a memória compartilhada.
- `build\apo\E2EHost.exe <dll> <seção> <segundos>`: roda o efeito em tempo real; com o
  MicPad aberto usando `MICPAD_SHM_NAME=<seção>`, mostra o que o "microfone" está levando.
  Foi assim que o caminho completo (clique no app → efeito) foi testado: tom de 440 Hz
  saiu em 440 Hz, amplitude certa, sem falhas, e a troca de som não se sobrepõe.
- `dotnet run --project tests\MicPad.Tests -c Release`: testes do app sem tocar áudio. Puxa a
  mixagem do fone do jeito que o NAudio faz e confere que sai igual ao som (foi o teste que
  faltou para pegar o chiado), e testa a biblioteca de cópias (migração, nomes repetidos,
  originais apagados).
- `MICPAD_DATA_DIR` aponta a biblioteca para outra pasta (testes ou uso portátil).
- `.\tools\test-real-mic.ps1`: teste no microfone real, com o efeito instalado. **Toca um bipe
  no seu microfone**, não rode durante uma chamada. `.\tools\apo-status.ps1` mostra as listas de
  efeitos do mic, o fim do log do efeito e (como administrador) se o `audiodg.exe` carregou a DLL.

## Estrutura

```
apo/                 efeito de áudio (C++)
  MicPadApo.cpp      APO: formatos, mistura, ressampling, correção de deriva
  micpad_shared.h    protocolo da memória compartilhada (anel 48 kHz estéreo)
  test/              ApoHarness (testes) e E2EHost (teste ponta a ponta)
  build.ps1
app/                 MicPad (C# / WPF / NAudio)
  Audio/             motor: anel do mic, saída do fone, decodificação, captura raw
  Install/           instalação com backup/restauração (roda elevado via UAC)
  ViewModels/ Models/ MainWindow.xaml
tests/MicPad.Tests/  testes do app
installer/           uninstall.ps1 (copiado para a pasta instalada)
tools/               MicProbe (grava o mic em normal/comunicação/raw), test-real-mic.ps1,
                     apo-status.ps1, make-icon.py (gera app\MicPad.ico e docs\icon.png)
docs/                icon.png
build.ps1            compila e testa tudo
install-app.ps1      instala o app no usuário (Menu Iniciar + Aplicativos instalados)
```
