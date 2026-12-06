<p align="center">
  <img src="docs/icon.png" width="96" alt="">
</p>

<h1 align="center">MicPad</h1>

<p align="center">Toque sons no seu microfone durante chamadas, lives e jogos.</p>

<p align="center">
  <a href="https://github.com/buddhadaiki/MicPad/releases/latest"><b>⬇ Baixar o MicPad</b></a>
</p>

![Janela do MicPad tocando um som](docs/screenshot.png)

O MicPad é uma mesa de sons para Windows. Você clica num som e quem está falando com você ouve
esse som junto com a sua voz: no Discord, no WhatsApp, no Meet, no OBS, nos jogos.

O diferencial: ele **não usa microfone virtual**, como VB-Cable ou Voicemeeter. Você não precisa
trocar o microfone em nenhum programa nem mexer em configurações de som. É o mesmo microfone de
sempre, só que agora com os seus sons.

Para isso, o MicPad se instala no microfone como um **efeito** do Windows (o mesmo tipo de
coisa que um driver usa para reduzir ruído). É por isso que algumas mensagens e botões falam em
"efeito".

## O que ele faz

- Toca sons direto no seu microfone, sem programas extras
- Um volume para quem te ouve (**No mic**) e outro para você (**No fone**)
- **Ouvir meu mic**: você escuta a própria voz no fone, se quiser
- Organiza os sons em pastas; é só arrastar os arquivos (ou uma pasta inteira) para a janela
- Aceita mp3, wav, m4a, aac, flac, wma, mp4 e aiff (ogg e opus ainda não)
- Guarda uma cópia de cada som, então você pode apagar ou mover os arquivos originais
- Mostra se está funcionando com uma bolinha colorida

## Do que precisa

- Windows 11
- Permissão de administrador no computador (o Windows vai pedir na instalação)

Não precisa instalar mais nada antes.

## Como instalar

1. Baixe o arquivo **MicPad-Setup** na [página de downloads](https://github.com/buddhadaiki/MicPad/releases/latest).
2. Abra o arquivo baixado.
3. O Windows pode mostrar o aviso **"O Windows protegeu o computador"**. Isso acontece com
   programas novos que ainda não são conhecidos pelo Windows. Clique em **Mais informações** e
   depois em **Executar assim mesmo**.
4. Quando o Windows perguntar se quer permitir alterações, clique em **Sim**.
5. Siga o instalador até o fim. O MicPad aparece no Menu Iniciar.

## Primeiro uso

1. Abra o MicPad.
2. No topo da janela, escolha o seu microfone.
3. Clique em **Instalar no microfone** e clique em **Sim** quando o Windows pedir.
   O som do computador some por alguns segundos e volta sozinho. Isso é normal.
4. Arraste os seus arquivos de som para a janela.

Pronto. Clique num som e ele toca no microfone.

## Usando

- **Clique num som** para tocar. Clique de novo para parar.
- Tocar outro som para o anterior.
- **Parar tudo** (ou a tecla **Esc**) para qualquer som.
- **+ Nova pasta** cria uma pasta para organizar os sons.
- **Botão direito num som**: renomear, mover para outra pasta, mostrar o arquivo ou remover.
- **Botão direito numa pasta**: renomear ou apagar. Ao apagar uma pasta, os sons dela vão
  para a Lixeira do Windows.
- Tudo é salvo sozinho. Não existe botão de salvar.

### A bolinha de status

| Cor      | O que quer dizer                                                     |
|----------|----------------------------------------------------------------------|
| Verde    | Tudo certo: algum programa está usando o microfone e ouve os sons    |
| Cinza    | Pronto para usar, mas nenhum programa está usando o microfone agora  |
| Vermelho | Algo precisa da sua atenção: leia a mensagem ao lado                 |

Quando aparece um botão ao lado da mensagem (por exemplo **Instalar no microfone** ou
**Atualizar efeito**), é só clicar nele.

### Dicas

- **No Discord e em programas parecidos**, escolha o microfone pelo nome em vez de "Padrão".
- **Para se ouvir no fone**, use o **Ouvir meu mic** do MicPad, e não a opção "Escutar este
  dispositivo" do Windows. Com as duas ligadas você se ouve em dobro. O MicPad avisa quando a
  do Windows está ligada.
- **Antes de clicar em instalar, atualizar ou remover**, saia da chamada: o som do computador
  some por alguns segundos.

## Problemas comuns

**A bolinha está vermelha e diz "Efeito não instalado neste microfone"**
Clique em **Instalar no microfone**. Isso pode acontecer depois de atualizar o driver do
microfone ou de trocar de microfone.

**A bolinha está vermelha e diz "Efeitos de áudio desativados neste microfone"**
Clique em **Corrigir** e em **Sim** quando o Windows pedir.

**A mensagem diz "Efeito parado: o Windows está usando “Voice Clarity”"**
Uma opção do Windows está desligando os efeitos do microfone. Clique em **Abrir
configurações**. Na página que abrir, em **Aprimoramentos de áudio**, escolha **Efeitos Padrão
do Dispositivo**. O MicPad volta a funcionar na hora.

**A mensagem pede para atualizar o efeito**
Clique em **Atualizar efeito** e em **Sim** quando o Windows pedir. Se você usava a versão 1.0,
isso também faz os sons chegarem em navegadores (WhatsApp Web, Meet, Discord no navegador).

**Um programa específico não recebe os sons**
Confira se ele está usando o mesmo microfone que você escolheu no MicPad (pelo nome, não
"Padrão"). Alguns poucos programas usam o microfone direto, sem passar
pelos efeitos do Windows, e esses não recebem os sons.

**O microfone parou de funcionar**
No MicPad, clique em **Mais opções** (canto superior direito) e em **Remover efeito do microfone**. O
microfone volta a ser como era antes do MicPad.

**Ao atualizar o MicPad, o instalador avisou que o efeito não foi atualizado**
Abra o MicPad e clique em **Atualizar efeito**.

**A desinstalação parou dizendo que não conseguiu tirar o efeito**
Nada foi removido. Abra o MicPad, clique em **Mais opções** > **Remover efeito do microfone** e
desinstale de novo.

**Tenho outro programa de sons, como o Soundpad**
Os dois funcionam juntos. O MicPad não mexe nos outros programas.

Se nada disso resolver, o menu **Mais opções** > **Abrir log de instalação** abre um arquivo com o
histórico do que aconteceu, que você pode mandar para quem estiver te ajudando.

## Como atualizar

Baixe o instalador da versão nova e abra por cima. Seus sons continuam lá. Se o instalador
oferecer **Atualizar o efeito no microfone**, deixe marcado (e saia da chamada antes, porque o
som some por alguns segundos).

Vindo da versão 1.0: depois de instalar, abra o MicPad e clique em **Atualizar efeito**. Só
assim os sons passam a chegar também nos navegadores.

## Como desinstalar

Vá em **Configurações do Windows > Aplicativos > Aplicativos instalados**, procure o **MicPad**
e clique em **Desinstalar**. O microfone volta a ser exatamente como era antes.

Seus sons não são apagados: eles continuam guardados na pasta `%APPDATA%\MicPad` (para abrir,
cole esse endereço na barra do Explorador de Arquivos). Se instalar o MicPad de novo, eles voltam.

Se quiser só desligar o MicPad do microfone, sem desinstalar: menu **Mais opções** > **Remover efeito do
microfone**.

## Para desenvolvedores

Como compilar, testar e como o MicPad funciona por dentro: [docs/DESENVOLVIMENTO.md](docs/DESENVOLVIMENTO.md).
