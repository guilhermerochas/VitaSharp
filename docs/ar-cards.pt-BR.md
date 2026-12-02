<!-- pair: ar-cards.md sha256=2b8b6a8a7a8e77bbb401536122418e52a79b2ef6fce47ff77a9f69e1b9bce1c3 -->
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
| Todos os jogos | **Configurações > Emulação > Ativar cartas VR** (junto da câmera traseira) | **Ajustes > Emulação > Ativar cartas VR** (chega na próxima atualização do app; a configuração já é a mesma e vem desligada) |
| Um jogo | página do jogo > **Ativar cartas VR** (padrão / ligado / desligado) | configurações do jogo (chega na próxima atualização do app) |
| Linha de comando | `--ar-cards=on` | - |

No Android, com a opção ligada, um botão na tela liga o modo VR durante o jogo (chega com a atualização do app).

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
alto da imagem). PDF ainda não é lido: exporte cada carta como imagem.

## Mover o Vita virtual

Os controles só valem com a opção ligada; desligada, toda tecla, botão e o mouse fazem o que já faziam. Os novos
(aproximar, afastar, segurar o cartão, analógico direito move o Vita) são remapeáveis em **Configurações > Controles**,
no grupo **Cartas VR (novo)**; as teclas de inclinar, girar e recentralizar são as do grupo de movimento de lá.

| Controle | O que faz |
| --- | --- |
| Botão do meio do mouse + arrastar | Gira (esquerda/direita) e inclina (cima/baixo) o Vita em volta do ponto para onde ele olha |
| `Shift` + botão do meio + arrastar | Anda sobre a mesa |
| Roda do mouse, `PageUp` / `PageDown` | Aproximar / afastar |
| `T` / `G` / `F` / `H` (`8` `2` `4` `6` do teclado numérico) | Inclinar para frente / trás / esquerda / direita |
| `Shift` + `T` / `G` / `F` / `H` | Andar para frente / trás / esquerda / direita sobre a mesa |
| `R` / `Y` (`7` `9` do teclado numérico) | Girar para esquerda / direita |
| `B`, `5` do teclado numérico ou a tecla `5` | Recentralizar: volta a "segurando o Vita sobre a mesa" |
| `M` segurado com o mouse sobre um cartão | Arrasta esse cartão na mesa (solte o `M` para largar) |
| `R3` do controle | Alterna o analógico direito entre o jogo e o Vita (enquanto ele move o Vita, o jogo o lê no centro) |
| Analógico direito (depois do `R3`) | Gira e inclina; com `L2` segurado anda, com `R2` segurado aproxima / afasta |
| Giroscópio do controle | Com **Usar giroscópio do controle** ligado (Configurações > Controles), girar o controle gira o Vita |

O `Shift` é o da esquerda: o `Shift` da direita também é o Select no mapeamento padrão do teclado. Os gatilhos fazem
L/R no mapeamento padrão do controle, então o jogo também vê L/R enquanto `L2` / `R2` estão segurados.

A janela que mostra a mesa de fora e os fundos sala e webcam chegam nas próximas atualizações desta funcionalidade; o
plano está no roadmap.

## O que a captura diz

O **Gravar tudo** (`F8`) registra de onde vem a imagem da câmera traseira: o log tem
`Camera: Back camera -> Ambiente AR virtual ...` com o fundo, os cartões na mesa (e se cada um veio da sua pasta ou é
um marcador genérico) e a pose do Vita virtual, e o `context.txt` tem o mesmo na linha `rear camera:`.
