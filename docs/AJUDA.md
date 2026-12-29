# Ajuda do MicPad

Para baixar e instalar, veja o [README](../README.md).

O MicPad entra no microfone como um **efeito** do Windows, o mesmo tipo de coisa que um driver usa
para reduzir ruído. É por isso que as mensagens e os botões falam em "efeito".

- [Usando](#usando)
- [Problemas comuns](#problemas-comuns)
- [Como atualizar](#como-atualizar)
- [Como desinstalar](#como-desinstalar)

## Usando

- **Arraste** arquivos ou uma pasta inteira para a janela. Formatos aceitos: mp3, wav, m4a, aac,
  flac, wma, mp4 e aiff (ogg e opus ainda não).
- **Clique num som** para tocar. Clique de novo para parar.
- Tocar outro som para o anterior.
- **Parar tudo** para qualquer som. A tecla **Esc** faz o mesmo com a janela do MicPad na frente.
- Ainda não há teclas de atalho para tocar sons de dentro do jogo.
- **+ Nova pasta** cria uma pasta para organizar os sons.
- **Botão direito num som**: renomear, mover para outra pasta, mostrar o arquivo ou remover.
- **Botão direito numa pasta**: renomear ou apagar. Ao apagar uma pasta, os sons dela vão
  para a Lixeira do Windows.
- Tudo é salvo sozinho. Não existe botão de salvar.

### A bolinha de status

| Cor      | O que quer dizer                                                     |
|----------|----------------------------------------------------------------------|
| Verde    | Tudo certo: algum programa está usando o microfone e ouve os sons    |
| Cinza    | Nenhum programa está usando este microfone agora                     |
| Vermelho | Algo precisa da sua atenção: leia a mensagem ao lado                 |

Quando aparece um botão ao lado da mensagem (por exemplo **Instalar no microfone** ou
**Atualizar efeito**), é só clicar nele.

Cinza no meio de uma chamada quer dizer que o programa está usando outro microfone.

### Dicas

- **No Discord e em programas parecidos**, escolha o microfone pelo nome em vez de "Padrão".
- **Para se ouvir no fone**, use o **Ouvir meu mic** do MicPad, e não a opção "Escutar este
  dispositivo" do Windows. Com as duas ligadas você se ouve em dobro. O MicPad avisa quando a
  do Windows está ligada.
- **Antes de clicar em instalar, atualizar ou remover**, saia da chamada: o som do computador
  some por alguns segundos.

## Problemas comuns

### A bolinha está vermelha e diz "Efeito não instalado neste microfone"

Clique em **Instalar no microfone**. Isso pode acontecer depois de atualizar o driver do
microfone ou de trocar de microfone.

### A bolinha está vermelha e diz "Efeitos de áudio desativados neste microfone"

Clique em **Corrigir** e em **Sim** quando o Windows pedir.

### A mensagem diz "Efeito parado: o Windows está usando “Voice Clarity”"

Uma opção do Windows está desligando os efeitos do microfone. Clique em **Abrir
configurações**. Na página que abrir, em **Aprimoramentos de áudio**, escolha **Efeitos Padrão
do Dispositivo**. O MicPad volta a funcionar na hora.

### A mensagem pede para atualizar o efeito

Clique em **Atualizar efeito** e em **Sim** quando o Windows pedir. Se você usava a versão 1.0,
isso também faz os sons chegarem em navegadores (WhatsApp Web, Meet, Discord no navegador).

### Um programa específico não recebe os sons

Confira se ele está usando o mesmo microfone que você escolheu no MicPad (pelo nome, não
"Padrão"). Alguns poucos programas usam o microfone direto, sem passar
pelos efeitos do Windows, e esses não recebem os sons.

### Estou me ouvindo em dobro

O Windows está repetindo o seu microfone no fone. Para desligar:

1. Aperte <kbd>Win</kbd> + <kbd>R</kbd>, digite `mmsys.cpl` e aperte <kbd>Enter</kbd>.
2. Na aba **Gravação**, clique duas vezes no seu microfone.
3. Na aba **Escutar**, desmarque **Escutar este dispositivo** e clique em **OK**.

### Nenhum microfone encontrado

Conecte o microfone ou o headset. O MicPad percebe sozinho.

### Outro MicPad aberto neste PC está com o microfone

Feche o MicPad que ficou aberto em outro usuário do Windows.

### O microfone parou de funcionar

No MicPad, clique em **Mais opções** (canto superior direito) e em **Remover efeito do microfone**. O
microfone volta a ser como era antes do MicPad.

### Ao atualizar o MicPad, o instalador avisou que o efeito não foi atualizado

Abra o MicPad e clique em **Atualizar efeito**.

### A desinstalação parou dizendo que não conseguiu tirar o efeito

Nada foi removido. Abra o MicPad, clique em **Mais opções** > **Remover efeito do microfone** e
desinstale de novo.

### Tenho outro programa de sons, como o Soundpad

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
