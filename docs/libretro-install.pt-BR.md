<!-- pair: libretro-install.md sha256=18c9091e2f5bbb2b5683c5dac1d85b6b1beefaeb72fa13d851858491d51af5c6 -->
# Jogos de PS Vita no seu frontend de libretro

*[English](libretro-install.md)*

Para quem joga num frontend de libretro. Você não precisa do aplicativo VitaSharp. Os passos usam o RetroArch como exemplo; em outro frontend,
os arquivos vão para as pastas dele com a mesma função.

> [!NOTE]
> Baixe o `vitasharp-libretro.zip` na [página de releases](https://github.com/guilhermerochas/VitaSharp/releases): o core e o instalador estão nele.
> Eles não incluem jogos, firmware nem código da Sony. Use os seus próprios jogos e licenças.

## 1. Copie o core

Feche o RetroArch e copie para a pasta dele (**Configurações > Diretório** mostra onde fica cada uma):

| O quê | Onde |
|---|---|
| Da pasta `core` do zip, os arquivos `.dll` (Windows), `.so` (Linux) ou `.dylib` (macOS), e a pasta `ffmpeg` (Windows e Linux) | `cores` |
| `vitasharp_libretro.info` | `info` |
| `PSVUPDAT.PUP` e `PSP2UPDAT.PUP`, o firmware e as fontes oficiais ([onde baixar os dois](../README.pt-BR.md#firmware-e-fontes-do-sistema)) | `system` |

O firmware é opcional e muitos jogos abrem sem ele. Ele é instalado na primeira vez que você abre um jogo.

## 2. Instale os seus jogos

Um jogo de PS Vita precisa ser descompactado com a licença antes de abrir. O programa **VitaSharp para libretro** (`VitaSharp.LibretroSetup`) faz
isso:

1. Escolha a **Pasta dos jogos**: para onde os jogos vão. O programa lembra dela.
2. Clique em **Instalar jogos** e escolha um ou mais arquivos `.pkg`, `.vpk` ou `.zip`, ou arraste-os para a janela.
3. Para cada `.pkg` ele pede a licença: escolha o seu `work.bin` ou `.rif`, ou cole o zRIF.

**Excluir o arquivo original depois de instalar** exclui o pacote quando o jogo está completo, e nenhum outro arquivo. Instale as atualizações e os
conteúdos adicionais do mesmo jeito, na mesma pasta.

## 3. Jogue

1. No RetroArch: **Carregar núcleo**, depois **Sony - PlayStation Vita (VitaSharp)**.
2. **Carregar conteúdo**, depois o `eboot.bin` do jogo. O instalador diz onde ele está, e **Abrir a pasta do jogo** leva você até lá.

A primeira abertura de um jogo é mais lenta.

### Toque com o mouse

Clique onde você tocaria. Em tela cheia o RetroArch esconde o ponteiro do mouse, então a imagem do jogo mostra um enquanto você mexe
o mouse (para desligar: **Menu rápido > Opções do núcleo > Ponteiro do mouse na tela cheia**). O botão direito do mouse
toca o painel traseiro.

Alguns jogos têm menus que só aceitam toque, como no console. No menu principal do Uncharted: Golden Abyss, arraste o item até o meio
e clique nele ali.

### Toque com o controle

Com um DualShock 4 ou DualSense, o touchpad do controle é a tela do Vita. Segure **L2** para tocar o painel traseiro, ou **R2** para
tocar os dois. Para desligar: **Menu rápido > Opções do núcleo > Touchpad do controle como tela do Vita**.

- **Windows:** ligue o controle com o cabo USB. Pelo Bluetooth ele normalmente não envia o touchpad.
- **Linux:** seu usuário precisa de permissão para ler o controle. Se o touchpad não fizer nada, crie o arquivo
  `/etc/udev/rules.d/70-vitasharp-touchpad.rules` com esta linha e conecte o controle de novo:
  `KERNEL=="hidraw*", KERNELS=="*:054C:*", MODE="0660", TAG+="uaccess"`
- Um programa que faz o controle parecer um de Xbox pode esconder o touchpad.

### Mais de um controle

Alguns jogos aceitam até quatro jogadores num PS TV. Com o jogo aberto, vá em **Menu rápido > Opções do núcleo**, mude **Console**
para **PlayStation TV**, feche o jogo e abra de novo. Cada jogador entra apertando um botão. Um jogador sai quando o **Tipo de dispositivo**
daquela porta fica em **Nenhum** (**Menu rápido > Controles**).

Com **PlayStation TV**, L2, R2, L3 e R3 também são do jogo. Num jogo que não os usa, não fazem nada.

### Jogos em que se inclina o console

Se o seu controle tem sensores de movimento que o RetroArch consegue ler, incline o controle. Se não, use o teclado numérico com o
**Num Lock** ligado: **8** e **5** inclinam para a frente e para trás, **4** e **6** para os lados, **7** e **9** giram. Também dá para
segurar o botão do meio do mouse e mover o mouse; o **2** desfaz o que o mouse girou.

### Imagem mais nítida

Em **Menu rápido > Opções do núcleo**, mude **Resolução interna** para **2x**, **3x** ou **4x**. Vale na hora,
também com o jogo aberto. Exige mais da placa de vídeo; **1x** é a resolução do próprio Vita.

### Mirar com o mouse

Em **Menu rápido > Opções do núcleo**, mude **Mouse como analógico** para **Analógico direito** (a câmera na maioria dos jogos) ou
**Analógico esquerdo**. Aperte **F11** para o cursor não sair da janela. O botão esquerdo continua tocando a tela.

## Você já tem o VitaSharp?

Abra o `eboot.bin` de um jogo instalado no aplicativo VitaSharp. Para usar também o firmware e os saves dele, crie um arquivo de texto chamado
`data-root.txt` na pasta `VitaSharp` da pasta `system` do RetroArch. A única linha é a pasta de dados do VitaSharp (no aplicativo:
**Configurações > Avançado > Pasta de dados**). A lista do RetroArch passa a acompanhar os jogos que você instala ou remove no aplicativo. Para
desligar: **Configurações > Avançado > Lista de jogos do frontend de libretro**.

Não rode o mesmo jogo nos dois ao mesmo tempo.

## Onde ficam os seus saves

Na pasta `saves` do RetroArch: `VitaSharp/savedata`, uma pasta por jogo. Copie essa pasta para ter um backup. Os saves feitos
com uma versão anterior são copiados para lá quando você abre o jogo. Com o `data-root.txt`, eles ficam na pasta de dados do
próprio VitaSharp.

## O que ainda não funciona

- O retrocesso, o run-ahead e o netplay do RetroArch: cada estado salvo para o jogo por mais tempo que um quadro, então o
  RetroArch não os oferece com este core. Os estados salvos (**Salvar estado** e **Carregar estado**) funcionam, menos
  enquanto uma caixa de texto ou de mensagem do jogo está aberta.
- Títulos de PSP, PSone e PlayStation Mobile.

## Gravar tudo (o F8 do desktop)

A mesma captura do F8 do app do desktop (log, imagens, entrada, GPU, um estado salvo), para um desenvolvedor achar o erro sem o
jogo. O **F8** do RetroArch é a captura de tela dele, então no core:

- Aperte **F12** durante o jogo para começar, jogue até o problema aparecer e aperte **F12** de novo para parar. Ela para sozinha
  depois de 60 segundos.
- Ou, sem teclado (controle, Android): **Menu rápido > Opções do núcleo > Gravar tudo (F12)**: **Ligado** começa, **Desligado** para
  e salva. Depois de 60 segundos ela para sozinha e volta a **Desligado**. O F12 muda a opção também.
- **Pré-gravação** no mesmo menu, **Ligado**, guarda também os 10 segundos antes de começar (para problemas que vêm e vão na hora).

A tela do RetroArch avisa quando a gravação começa e onde ela foi salva: a pasta `captures` dentro de `VitaSharp`, na pasta `system`
do RetroArch (ou na pasta de dados escolhida no `data-root.txt`), um zip por gravação, igual no Windows, Linux, macOS e Android. O zip
não tem arquivos do jogo, licenças nem o nome de usuário.

O log do core, o `vitasharp.log` ao lado, é gravado durante o jogo. O Explorador do Windows pode mostrar a data da sessão anterior
até o RetroArch fechar; as linhas dentro estão atualizadas.

## Deu errado?

- **O instalador deu erro:** o arquivo `libretro-setup.log`, na sua pasta dos jogos, tem os detalhes.
- **Um botão ou um clique não faz nada no jogo:** aperte algumas vezes e procure no `vitasharp.log` (pasta `system` do RetroArch,
  dentro de `VitaSharp`) as linhas com `libretro: input:`. Se o botão está lá, o RetroArch o passou adiante, e o jogo pode não usá-lo.
- **Um jogo trava, pisca, fica lento ou mostra algo errado:** grave com **Gravar tudo** (acima) e mande o zip que ele deixa.
- **Qualquer outra coisa:** [relate](../README.pt-BR.md#relatar-um-bug) com o arquivo `vitasharp.log`, que fica na pasta
  `system` do RetroArch, dentro de `VitaSharp`, e o `libretro-setup.log`. Eles não têm o seu nome de usuário nem as suas licenças.
