<!-- pair: libretro-install.md sha256=c6cbcaf53e7057f0a4170b4be5a1b57d9132156c10767847fd1a4cf7826b45ce -->
# Jogos de PS Vita no RetroArch

*[English](libretro-install.md)*

Para quem joga só no RetroArch. Você não precisa do aplicativo VitaSharp: o programa **VitaSharp para libretro**
(`VitaSharp.LibretroSetup`) põe o core, o seu firmware e os seus jogos no lugar, e os jogos aparecem no RetroArch já com imagem.

> [!NOTE]
> Este programa ainda não tem um download pronto: por enquanto é preciso [compilá-lo do código (em inglês)](notes/libretro.md#the-installer).
> Ele não inclui jogos, firmware nem código da Sony. Use os seus próprios jogos e licenças.

## Do que você precisa

- O RetroArch no Windows, Linux ou macOS, aberto pelo menos uma vez. **Feche o RetroArch** antes de instalar alguma coisa.
- Uma placa de vídeo com Vulkan.
- Os seus jogos: um `.pkg` com a licença (um arquivo `work.bin` ou `.rif`, ou o texto zRIF), ou um `.vpk` ou `.zip`.

## 1. Instale o core

1. Abra o **VitaSharp para libretro**. A primeira linha mostra o RetroArch encontrado. Se for o errado ou nenhum, clique em
   **Escolher pasta** e escolha a pasta que tem o arquivo `retroarch.cfg`.
2. Na linha **Core do VitaSharp**, clique em **Instalar**. Se ele pedir uma pasta, escolha a que tem os arquivos do core.

## 2. Instale o firmware (opcional, recomendado)

Muitos jogos abrem sem ele. Com ele, os jogos usam as bibliotecas e as fontes do próprio console.

1. Baixe o software do sistema no site da PlayStation. O arquivo é o `PSVUPDAT.PUP`.
2. Na linha **Firmware**, clique em **Instalar** e escolha o arquivo. Faça o mesmo com o pacote de fontes, que é outro
   `PSVUPDAT.PUP` ([onde baixar os dois](../README.pt-BR.md#firmware-e-fontes-do-sistema)).

## 3. Instale os seus jogos

1. Na linha **Jogos**, clique em **Instalar jogo** e escolha o arquivo. Também dá para arrastá-lo para a janela.
2. Um `.pkg` pede a licença: escolha o seu `work.bin` ou `.rif`, ou cole o zRIF.
3. Espere a mensagem de que o jogo está no RetroArch. Se você cancelar, o jogo não entra na lista.

## 4. Jogue

1. Abra o RetroArch e vá em **Listas de reprodução**, depois **Sony - PlayStation Vita**.
2. Escolha o jogo e depois **Executar**.

A primeira abertura de um jogo é mais lenta. Os jogos da lista têm o próprio ícone como imagem. A coleção do RetroArch tem a
capa de pouquíssimos jogos de PS Vita; quando tiver a do seu, **Baixar miniaturas**, no jogo, traz a capa. Uma imagem que
você mesmo pôs fica.

### Toque com o mouse

Clique onde você tocaria. Em tela cheia o RetroArch esconde o ponteiro do mouse, então a imagem do jogo mostra um enquanto você mexe
o mouse (para desligar: **Menu rápido > Opções do núcleo > Mouse pointer over the picture in full screen**). O botão direito do mouse
toca o painel traseiro.

Alguns jogos têm menus que só aceitam toque, como no console. No menu principal do Uncharted: Golden Abyss, arraste o item até o meio
e clique nele ali.

### Mais de um controle

Alguns jogos aceitam até quatro jogadores num PS TV. Com o jogo aberto, vá em **Menu rápido > Opções do núcleo**, mude **Console**
para **pstv**, feche o jogo e abra de novo. Cada jogador entra apertando um botão. Um jogador sai quando o **Tipo de dispositivo**
daquela porta fica em **Nenhum** (**Menu rápido > Controles**).

Com **pstv**, L2, R2, L3 e R3 também são do jogo. Num jogo que não os usa, não fazem nada.

### Jogos em que se inclina o console

Se o seu controle tem sensores de movimento que o RetroArch consegue ler, incline o controle. Se não, use o teclado numérico com o
**Num Lock** ligado: **8** e **5** inclinam para a frente e para trás, **4** e **6** para os lados, **7** e **9** giram. Também dá para
segurar o botão do meio do mouse e mover o mouse; o **2** desfaz o que o mouse girou.

### Mirar com o mouse

Em **Menu rápido > Opções do núcleo**, mude **Mouse as a stick** para **right** (o analógico direito, a câmera na maioria dos jogos) ou
**left** (o esquerdo). Aperte **F11** para o cursor não sair da janela. O botão esquerdo continua tocando a tela.

## Você já tem o VitaSharp?

O RetroArch pode usar os mesmos jogos, firmware e saves, sem copiar nada:

1. No **VitaSharp para libretro**, instale o core.
2. Na linha **VitaSharp instalado**, clique em **Escolher pasta** e escolha a pasta de dados do VitaSharp (no aplicativo:
   **Configurações > Avançado > Pasta de dados**). Todos os seus jogos entram na lista.

Depois disso não há nada para rodar: ao instalar ou remover um jogo no aplicativo VitaSharp, a lista do RetroArch acompanha.
Para desligar: **Configurações > Avançado > Lista de jogos do RetroArch**, no aplicativo VitaSharp.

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

## Deu errado?

- **O jogo não está na lista:** feche o RetroArch e abra de novo. Se você instala os jogos pelo aplicativo VitaSharp, abra-o
  uma vez também.
- **O RetroArch está sem a pasta de sistema:** no RetroArch, **Configurações > Diretório > Sistema/BIOS**.
- **A lista está num formato que este programa não altera:** no RetroArch, **Configurações > Listas de reprodução**, desligue
  **Salvar listas usando o formato antigo** e **Compactar listas de reprodução**.
- **Um botão ou um clique não faz nada no jogo:** aperte algumas vezes e procure no `vitasharp.log` (pasta `system` do RetroArch,
  dentro de `VitaSharp`) as linhas com `libretro: input:`. Se o botão está lá, o RetroArch o passou adiante, e o jogo pode não usá-lo.
- **Qualquer outra coisa:** [relate](../README.pt-BR.md#relatar-um-bug) com os arquivos `vitasharp.log` e
  `libretro-setup.log`, que ficam na pasta `system` do RetroArch, dentro de `VitaSharp`. Eles não têm o seu nome de usuário nem as
  suas licenças.
