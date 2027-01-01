<!-- pair: ar-cards.md sha256=d676c9f7b57245d2b9252bfa319e697b7ff5c664c473a6f40d6bf7e5370bebfd -->
# Cartas VR (Ambiente AR virtual)

[English](ar-cards.md) | **Português**

Alguns jogos do Vita usam a câmera traseira para olhar cartões AR impressos sobre uma mesa e desenhar coisas em cima
deles. No PC ou no celular não há um Vita para apontar para a mesa, então o VitaSharp pode dar ao jogo uma **mesa
virtual**: a câmera traseira do Vita mostra uma mesa com as suas cartas, vista de um Vita virtual que você move, e os
sensores de movimento do Vita (acelerômetro e giroscópio) seguem esse mesmo Vita virtual, então a imagem e os sensores
sempre concordam.

## Desligada por padrão

A opção se chama **Ativar cartas VR** e vem **desligada por padrão**, no Desktop e no Android, para todos os jogos e por
jogo. Desligada, nada muda em nenhum jogo: as câmeras e os sensores de movimento continuam com as configurações deles,
exatamente como antes. Ligue só nos jogos que usam cartas AR.

| Onde | Desktop | Android |
| --- | --- | --- |
| Todos os jogos | **Configurações > Emulação > Ativar cartas VR** (junto da câmera traseira) | **Ajustes > Câmeras > Ativar cartas VR** |
| Um jogo | página do jogo > **Ativar cartas VR** (padrão / ligado / desligado); ou, jogando, `Tab` > **Ativar cartas VR neste jogo** (vale na hora e fica salvo como escolha do jogo) | página do jogo > **Ativar cartas VR** (ligado / desligado; a escolha do jogo vence os Ajustes, **Voltar ao padrão de Ajustes** volta aos Ajustes) |
| Linha de comando | `--ar-cards=on` | - |

No Android, com a opção ligada (nos Ajustes ou só naquele jogo), a tela do jogo ganha um **botão de cartas** (o botão
com a carta à direita do botão de pausa, que some e volta junto com ele). O modo VR começa ligado; o botão desliga e
liga na hora, sem reiniciar o jogo (apagado = desligado: o jogo volta a ver a câmera e os sensores do próprio
celular). Ligado, girar o celular gira o Vita virtual (o giroscópio do celular, como o giroscópio do controle no
Desktop). Com a opção desligada não há botão e nada muda. Uma captura Gravar tudo (F8) diz em que estado estava
(linha `ar cards:` do relatório).

## As suas cartas: a pasta das cartas

Os jogos reconhecem **só as cartas deles**. O VitaSharp não as inclui: você fornece uma imagem de cada carta (um scan,
uma foto ou uma imagem exportada das cartas que você imprimiu). Coloque-as na pasta **`ar-cards`** dentro da sua
[pasta de dados](../README.pt-BR.md#onde-ficam-os-seus-dados), com o número da carta no nome: `1.png`, `2.png` ...
`6.png` (`.jpg` e `.jpeg` também servem).

| Sistema | Pasta das cartas |
| --- | --- |
| Windows | `%APPDATA%\VitaSharp\ar-cards` |
| Linux | `~/.local/share/VitaSharp/ar-cards` |
| macOS | `~/Library/Application Support/VitaSharp/ar-cards` |
| Android | `/sdcard/.vitasharp/ar-cards` (sem "Acesso a todos os arquivos": `Android/data/io.github.vitasharp/files/ar-cards`) |

A pasta é criada (vazia) quando você liga a opção; **Configurações > Emulação > Pasta das cartas VR > Abrir pasta das
cartas** a abre. Carta sem imagem mostra um marcador genérico (`01` ... `06`, uma moldura preta com o número), que só
existe para testes: os jogos não o reconhecem. Recorte cada imagem na face da carta, em pé (a borda de cima da carta no
alto da imagem). A carta na mesa virtual mantém a proporção da imagem, sem esticar: o lado menor tem 8 cm. A imagem
da carta inteira (mais alta que larga, o marcador quadrado em cima do número) vira uma carta em pé; a imagem quadrada
só do marcador vira um quadrado de 8 cm. O log avisa quando a imagem não é quadrada, com o tamanho que a carta ganha
na mesa.

Você também pode pôr na pasta o PDF das cartas que imprimiu (por exemplo `cartas.pdf`): o VitaSharp usa as imagens JPEG
de dentro dele, na ordem em que estão no arquivo, como as cartas 1, 2, ... 6; uma imagem solta (`1.png`...) vale mais que
o PDF para a carta dela. PDF com as cartas desenhadas em vetor, ou com imagens que não são JPEG (Flate, JPEG 2000), não
dá carta nenhuma: o painel e o log avisam, e aí você salva cada carta como imagem.

## Mover o Vita virtual

Os controles só valem com a opção ligada; desligada, toda tecla, botão e o mouse fazem o que já faziam. Os novos
(aproximar, afastar, segurar o cartão, analógico direito move o Vita) são remapeáveis em **Configurações > Controles**,
no grupo **Cartas VR (novo)**; as teclas de inclinar, girar e recentralizar são as do grupo de movimento de lá.

| Controle | O que faz |
| --- | --- |
| Botão do meio do mouse + arrastar | Gira (esquerda/direita) e inclina (cima/baixo) o Vita em volta do ponto para onde ele olha |
| `Shift` + botão do meio + arrastar | Anda sobre a mesa |
| Roda do mouse, `PageUp` / `PageDown` | Aproximar / afastar |
| `T` / `G` / `F` / `H` (`8` `5` `4` `6` do teclado numérico) | Inclinar para frente / trás / esquerda / direita |
| `Shift` + `T` / `G` / `F` / `H` | Andar para frente / trás / esquerda / direita sobre a mesa |
| `R` / `Y` (`7` `9` do teclado numérico) | Girar para esquerda / direita |
| `B`, `2` do teclado numérico ou a tecla `2` | Recentralizar: volta a "segurando o Vita sobre a mesa" |
| `M` segurado com o mouse sobre um cartão | Arrasta esse cartão na mesa (solte o `M` para largar) |
| `R3` do controle | Alterna o analógico direito entre o jogo e o Vita (enquanto ele move o Vita, o jogo o lê no centro) |
| Analógico direito (depois do `R3`) | Gira e inclina; com `L2` segurado anda, com `R2` segurado aproxima / afasta |
| Giroscópio do controle | Com **Usar giroscópio do controle** ligado (Configurações > Controles), girar o controle gira o Vita |

O `Shift` é o da esquerda; o da direita só conta enquanto o seu mapeamento do teclado não o usa para nada (o
mapeamento padrão faz dele o Select). Enquanto o `R3` deu o analógico direito ao Vita, o jogo não recebe esse analógico
nem o `L2` / `R2` (que o mapeamento padrão do controle faz de L/R); outro `R3` os devolve ao jogo.

Um mapeamento do teclado salvo antes dessas teclas existirem recebe cada uma que ele ainda não usa, também num controle
que já tem outras teclas (só o teclado numérico em "inclinar para a esquerda" recebe o `F` também). Uma tecla que o
seu mapeamento usa para outra coisa continua lá: o painel diz quais ("Teclas usadas por outros controles: T") e o log
tem uma linha para cada uma (`Input: default key T (TiltForward) is bound to TouchFront ...`); troque em
**Configurações > Controles** se quiser.
Com a opção ligada, uma tecla ligada a um controle das cartas VR (zoom, segurar a carta, o painel) e também a um botão
do Vita faz só o das cartas: segurar `M` num mapeamento que também faz do `M` o botão PS arrasta a carta e o jogo não
vê o PS (o log diz: `Input: key M is bound to ArGrabCard and to PS ...`). Com a opção desligada a tecla faz o que o
mapeamento manda.

O mouse aponta na tela do jogo como você a vê: o jogo mostra a imagem 4:3 da câmera na tela inteira de 960 x 544,
com o alto e o pé cortados, e o `M` pega a carta sob o ponteiro também perto das bordas.

## O painel Ambiente AR virtual

O `Tab` (remapeável: **Configurações > Controles > Cartas VR (novo)**) abre e fecha um painel à direita da janela do
jogo, com a opção ligada ou desligada; o jogo continua rodando atrás e aparece através do painel (85% opaco), e os
cliques no painel nunca chegam ao jogo (com **Cliques e toques só para o jogo** ligado, um clique num ponto vazio do
painel, longe dos interruptores, botões e cartões, toca o jogo embaixo dele).

| Parte do painel | O que faz |
| --- | --- |
| Ativar cartas VR neste jogo | Liga ou desliga a opção na hora, sem reiniciar o jogo: ligada, a câmera traseira mostra a mesa e os sensores de movimento seguem o Vita virtual; desligada, a câmera traseira e os sensores voltam às suas configurações. A escolha fica salva como a do jogo (a página do jogo a mostra) |
| Cliques e toques só para o jogo | Ligado, todo clique (e toque) na tela do jogo é um toque normal da tela frontal, como com a opção desligada, e nenhum gesto do mouse mexe no Vita virtual ou nos cartões (botão do meio arrastando, roda, `M` + ponteiro); as teclas e o controle continuam movendo o Vita. Ligue depois de posicionar os cartões e desligue para arrastá-los de novo. Desligado por padrão; fica salvo como escolha do jogo (`--ar-cards-touch-only=on`) |
| Vista de cima | A mesa, os cartões e o Vita (um ponto onde está a lente, uma linha até onde ele olha); o cartão selecionado tem contorno azul. Arraste um cartão para movê-lo (ele fica na mesa) |
| `01` ... `06` | A caixa põe o cartão na mesa ou o tira; um clique no número seleciona o cartão |
| Todos / Nenhum / Só o selecionado | Quais cartões ficam na mesa |
| Girar 15° | Gira o cartão selecionado |
| Olhar o selecionado | O Vita vai para cima do cartão selecionado |
| Distância `-` / `+` | A distância do Vita até o ponto para onde ele olha (2 cm por clique) |
| Fundo | Tudo escuro, uma sala simples ou **Webcam** ("Minha webcam atrás") atrás da mesa |

## O fundo

**Configurações > Emulação > Fundo das cartas VR** (ou `--ar-cards-background=dark|room|webcam`) escolhe o que fica
atrás da mesa quando o jogo começa; o painel o troca durante o jogo. **Minha webcam atrás** mostra a imagem da sua webcam
atrás da mesa e dos cartões (a webcam da **Câmera traseira** nas mesmas configurações; se o jogo já a usa, a mesma
imagem, a webcam é aberta uma vez só). Sem webcam, ou antes de ela mandar uma imagem, o fundo fica cinza e o painel avisa
("Sem webcam"); o log tem o mesmo aviso. O padrão é tudo escuro.

A imagem é suavizada onde importa: 4 amostras por pixel nas bordas das cartas e da mesa, e cada carta lida no tamanho
que tem na tela (uma imagem grande vista de longe é tirada pela média, sem pular pixels), então as bordas dos
marcadores são linhas retas, não degraus.

## O que a captura diz

O **Gravar tudo** (`F8`) registra de onde vem a imagem da câmera traseira: o log tem
`Camera: Back camera -> Ambiente AR virtual ...` com o fundo, os cartões na mesa (e se cada um veio da sua pasta ou é
um marcador genérico) e a pose do Vita virtual, e o `context.txt` tem o mesmo na linha `rear camera:`. O
`camera_back_last.png` é o último quadro que o jogo leu da câmera traseira, do jeito que ele recebeu (convertido de
volta em imagem a partir do formato do jogo), e o `context.txt` diz o número desse quadro, o formato de saída pedido pelo jogo (ex.: `format=5 (ABGR)`) e, em
ARGB/ABGR, os bytes de alfa que ele recebeu (`alpha 255..255`: o Vita escreve 255 em todo pixel) na linha
`rear camera last read:`.
