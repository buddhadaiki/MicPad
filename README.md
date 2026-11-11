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
- Pastas, arrastar e soltar arquivos ou pastas inteiras (mp3, wav, m4a, flac, wma, ogg…)
- Guarda uma cópia de cada som, então você pode apagar ou mover os originais
- Mostra se o efeito está ativo e quantos programas estão ouvindo o microfone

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
- [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)
- Permissão de administrador uma vez, para instalar o efeito no microfone

## Instalação

Ainda não há versão pronta para baixar. Compile a partir do código (veja [Compilar](#compilar))
e instale:

```powershell
git clone https://github.com/buddhadaiki/MicPad.git
cd MicPad
.\build.ps1
.\install-app.ps1
```

O `install-app.ps1` instala o MicPad para o seu usuário, em `%LOCALAPPDATA%\Programs\MicPad`,
com atalho no Menu Iniciar. Ele não precisa de administrador.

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
| Verde    | Efeito ativo, com quantos programas estão ouvindo o microfone       |
| Cinza    | Efeito instalado, mas nenhum programa está usando o microfone agora |
| Vermelho | Efeito não instalado neste microfone                                |

Dicas:

- No Discord e programas parecidos, escolha o microfone pelo nome em vez de "Padrão". O
  "Padrão" pode usar o dispositivo de comunicação do Windows, que nem sempre é o mesmo.
- Use o **Ouvir meu mic** em vez da opção do Windows "Escutar este dispositivo". Com as duas
  ligadas você se ouve em dobro; o MicPad avisa quando a do Windows está ligada.

## Desinstalar

- **Configurações > Aplicativos > Aplicativos instalados > MicPad > Desinstalar** tira o
  efeito do microfone e remove o app. Seus sons em `%APPDATA%\MicPad` continuam guardados.
- Para tirar só o efeito: menu **⋯** > **Remover efeito do microfone**. O MicPad restaura a
  configuração original do microfone.

## Solução de problemas

- **Status vermelho**: o efeito não está instalado nesse microfone. Atualizar o driver do
  microfone pode apagar o registro do efeito; é só instalar de novo.
- **Um programa não recebe os sons**: programas que abrem o microfone em modo *raw* ou
  exclusivo pulam os efeitos do Windows. Discord, Teams, Zoom, OBS e a maioria dos jogos usam
  o modo normal.
- **O microfone parou de funcionar**: remova o efeito pelo menu **⋯** e confira os logs:
  - instalação: `C:\ProgramData\MicPad\install.log`
  - efeito: `C:\ProgramData\MicPad\apo\apo.log`
- **Outro soundboard que também usa efeito no microfone** (o Soundpad, por exemplo): os dois
  convivem, e a instalação não mexe nos efeitos dos outros programas.

## Compilar

Requisitos:

- .NET 8 SDK
- Visual Studio Build Tools com C++ (MSVC)

```powershell
.\build.ps1
```

Compila o efeito (C++), roda os testes e publica o app em `dist\`. Se o Windows SDK instalado
não tiver os headers necessários, o script baixa uma vez o SDK oficial do NuGet (~200 MB) para
`.tools\winsdk`.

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

- O efeito é registrado como **efeito de modo** (MFX) nos modos padrão, fala e comunicação.
  O modo *raw* fica sem os sons; é dele que o **Ouvir meu mic** lê a sua voz.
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
installer/        desinstalador
docs/             imagens do README
build.ps1         compila e testa tudo
install-app.ps1   instala o app para o usuário
```
