<!-- pair: ar-cards.md sha256=38b56a30e9f1ed8b7b9c5d460c4f60cebe09d73793dbfa33a1ba700429d488c7 -->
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

| Controle | O que faz |
| --- | --- |
| `B`, `5` do teclado numérico ou a tecla `5` | Recentralizar: volta a "segurando o Vita sobre a mesa" |

Os outros controles (mouse, teclado, controle, a janela que mostra a mesa de fora, os fundos sala e webcam) chegam nas
próximas atualizações desta funcionalidade; o plano está no roadmap.

## O que a captura diz

O **Gravar tudo** (`F8`) registra de onde vem a imagem da câmera traseira: o log tem
`Camera: Back camera -> Ambiente AR virtual ...` com o fundo, os cartões na mesa (e se cada um veio da sua pasta ou é
um marcador genérico) e a pose do Vita virtual, e o `context.txt` tem o mesmo na linha `rear camera:`.
