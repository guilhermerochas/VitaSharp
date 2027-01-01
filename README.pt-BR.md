<!-- pair: README.md sha256=f5c50b7eb08b82025fd5d317e5006cb0f5af647ee678cb3aac7731ef840ed20c -->
<div align="center">

[English](README.md) | **Português**

<img src="docs/assets/banner.svg" alt="VitaSharp" width="520">

## VitaSharp: um emulador de PlayStation Vita escrito em C#

Roda jogos comerciais do Vita e o próprio software de sistema do console, sem núcleo nativo: um JIT ARMv7, um
renderizador Vulkan e mais de 1.100 funções do sistema reimplementadas, tudo em .NET 10.

[![Licença: GPL v3](https://img.shields.io/badge/license-GPLv3-blue.svg)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Vulkan 1.3](https://img.shields.io/badge/Vulkan-1.3-AC162C.svg)](https://www.vulkan.org/)
[![Estado: experimental](https://img.shields.io/badge/status-experimental-orange.svg)](docs/compatibility.pt-BR.md)

<br>

<img src="docs/assets/screenshots/shell-home.webp" alt="A tela inicial do PS Vita com os jogos instalados, rodando no VitaSharp" width="760">

<sub><i>A tela inicial real do PS Vita (o <code>shell.self</code> do firmware) rodando no VitaSharp.</i></sub>

</div>

---

**Conteúdo:** [Começo rápido](#começo-rápido) · [O que é](#o-que-é) · [Estado atual](#estado-atual) · [Progresso](#progresso) ·
[Requisitos](#requisitos) · [Instalação](#instalação) · [Firmware e fontes do sistema](#firmware-e-fontes-do-sistema) ·
[Seu primeiro jogo](#seu-primeiro-jogo) · [Controles](#controles) · [Opções principais](#opções-principais) ·
[Relatar um bug](#relatar-um-bug) · [Onde ficam os seus dados](#onde-ficam-os-seus-dados) · [Desenvolvimento](#desenvolvimento) ·
[Licença e créditos](#licença-e-créditos)

## Começo rápido

1. Baixe o VitaSharp do seu sistema na página de **Releases** ([Instalação](#instalação)).
2. Abra: o launcher (a sua biblioteca de jogos) aparece.
3. Clique em **Instalar pkg / vpk** e escolha um jogo tirado do seu próprio console ([Seu primeiro jogo](#seu-primeiro-jogo)).
4. Selecione o jogo e aperte **Jogar**.
5. Opcional: instale o firmware oficial e o pacote de fontes dele para ter a tela inicial real do Vita
   ([Firmware e fontes do sistema](#firmware-e-fontes-do-sistema)).

> [!IMPORTANT]
> O VitaSharp não inclui jogos, firmware nem código da Sony. Use jogos e licenças tirados do seu próprio console e
> baixe a atualização do sistema (`PSVUPDAT.PUP`) no site da PlayStation. Pirataria não é suportada.

## O que é

O VitaSharp emula o PS Vita num PC (Windows, Linux, macOS) e em celulares Android. Ele roda o código ARM do console,
traduz o trabalho da GPU do Vita para Vulkan e reimplementa as bibliotecas do sistema que os jogos chamam. Com o
firmware oficial instalado ele também roda o software do próprio Vita: a tela de bloqueio, a tela inicial, a LiveArea
e os jogos abertos por elas.

É um projeto de pesquisa em desenvolvimento ativo. Muitos jogos já chegam ao gameplay, mas nenhum tem garantia de
rodar do começo ao fim, e alguns ainda não abrem.

<table>
<tr>
<td width="33%"><img src="docs/assets/screenshots/killzone-mercenary.webp" alt="Killzone: Mercenary" width="300"><br><sub><b>Killzone: Mercenary</b>, campanha</sub></td>
<td width="33%"><img src="docs/assets/screenshots/uncharted.webp" alt="Uncharted: Golden Abyss" width="300"><br><sub><b>Uncharted: Golden Abyss</b>, primeiro capítulo</sub></td>
<td width="33%"><img src="docs/assets/screenshots/gravity-rush.webp" alt="Gravity Rush" width="300"><br><sub><b>Gravity Rush</b>, abertura</sub></td>
</tr>
<tr>
<td><img src="docs/assets/screenshots/god-of-war.webp" alt="God of War Collection" width="300"><br><sub><b>God of War Collection</b>, combate</sub></td>
<td><img src="docs/assets/screenshots/persona-4-golden.webp" alt="Persona 4 Golden" width="300"><br><sub><b>Persona 4 Golden</b>, abertura</sub></td>
<td><img src="docs/assets/screenshots/shell-livearea.webp" alt="A LiveArea do Uncharted" width="300"><br><sub><b>Sistema do Vita</b>, a LiveArea de um jogo</sub></td>
</tr>
</table>

<div align="center">
<picture>
  <source media="(prefers-color-scheme: light)" srcset="docs/assets/launcher-light.png">
  <img src="docs/assets/launcher.png" alt="O launcher do VitaSharp: a biblioteca de jogos" width="760">
</picture>

<sub><i>A biblioteca de jogos do launcher do desktop (entradas de homebrew de exemplo; o tema claro segue o tema do seu GitHub).</i></sub>
</div>

<p><b>No Android</b> (Redmi Note 14, Mali-G57):</p>

<table>
<tr>
<td rowspan="3" width="40%" valign="top"><img src="docs/assets/screenshots/android-library.webp" alt="A biblioteca de jogos do app VitaSharp" width="260"><br><sub><b>Biblioteca</b>, a lista de jogos do app</sub></td>
<td width="60%"><img src="docs/assets/screenshots/android-killzone-mercenary.webp" alt="Killzone: Mercenary num celular com os controles na tela" width="420"><br><sub><b>Killzone: Mercenary</b>, campanha, controles na tela</sub></td>
</tr>
<tr>
<td width="60%"><img src="docs/assets/screenshots/android-pause-menu.webp" alt="O menu de pausa com save states e Gravar tudo" width="420"><br><sub><b>Menu de pausa</b>, save states e Gravar tudo</sub></td>
</tr>
<tr>
<td width="60%"><img src="docs/assets/screenshots/android-uncharted.webp" alt="Uncharted: Golden Abyss num celular" width="420"><br><sub><b>Uncharted: Golden Abyss</b>, o Prólogo, 30 fps</sub></td>
</tr>
</table>

## Estado atual

| Área | Estado |
| --- | --- |
| **Jogos de PS Vita** | 37 testados: 24 chegam ao gameplay (Killzone: Mercenary, Uncharted: Golden Abyss, Gravity Rush, God of War Collection, FIFA 13, Persona 4 Golden, LittleBigPlanet, Tearaway, WRC 4, Skullgirls, Devious Dungeon...), 12 chegam aos menus, 1 sem confirmação. Lista completa: [compatibilidade](docs/compatibility.pt-BR.md) |
| **Sistema do Vita** (a tela inicial real) | Funciona com o firmware instalado: configuração inicial, tela de bloqueio, tela inicial, LiveArea, abrir e retomar jogos ([detalhes](docs/notes/system-apps.md)) |
| **Windows** (x64) | A plataforma mais testada: launcher, janela do jogo, Sistema do Vita, todas as ferramentas de diagnóstico |
| **Linux** (x64) | Compila e roda; testado no Debian 12 |
| **macOS** (Apple silicon) | Compila e gera pacotes; ainda sem teste num Mac |
| **Android** (arm64) | App próprio; testado num Redmi Note 14 (Mali-G57). O desempenho é o principal trabalho em andamento ([Android](docs/user-guide.pt-BR.md#android)) |
| **Jogos de PSP e PSone** | Em andamento: o núcleo da CPU do PSP está escrito e o emulador de PSP do próprio Vita está sendo colocado de pé, mas jogos de PSP e PSone ainda não rodam; o a camada de compat de PSP ainda não passa do início ([notas do PSP](docs/notes/psp-compat.pt-BR.md)) |
| **PlayStation Mobile (PSM)** | Os jogos e o runtime do PSM se instalam; rodá-los está em andamento |
| **Multijogador local (ad hoc)** | Primeira parte: grupos ad hoc do PSP entre instâncias do VitaSharp na mesma rede |

Os defeitos conhecidos estão listados por jogo na [lista de compatibilidade](docs/compatibility.pt-BR.md); o plano de trabalho é mantido fora do repositório.

## Progresso

Quanto do software de sistema do console o VitaSharp reimplementa, gerado pelo `build/hle-status` a partir do firmware
e dos jogos de teste ([progresso por biblioteca](docs/hle/progress.md)).

[![imports dos jogos](docs/assets/status/badge-games.svg)](docs/hle/progress.md)
[![imports do sistema](docs/assets/status/badge-system.svg)](docs/hle/progress.md)
[![funções do VitaSDK](docs/assets/status/badge-vitasdk.svg)](docs/hle/progress.md)
[![exports do firmware 3.74](docs/assets/status/badge-overall.svg)](docs/hle/progress.md)
[![exports de kernel do firmware 3.74](docs/assets/status/badge-kernel.svg)](docs/hle/progress.md)
[![Compat 6.61](docs/assets/status/badge-compat.svg)](docs/compat/progress.pt-BR.md)

<table>
<tr>
<td width="50%" valign="top" align="center">
<a href="docs/hle/progress.md">
<picture>
  <source media="(prefers-color-scheme: light)" srcset="docs/assets/status/progress-map-light.svg">
  <img src="docs/assets/status/progress-map.svg" alt="Mapa de progresso do HLE: uma célula por biblioteca do firmware, bibliotecas de usuário e de kernel em regiões separadas, do tamanho das funções exportadas e com a cor de quantas estão implementadas" width="100%">
</picture>
</a>
<br><sub><b>PS Vita:</b> uma célula por biblioteca do firmware (usuário e kernel), do tamanho das suas funções e com a
cor de quantas estão implementadas.</sub>
</td>
<td width="50%" valign="top" align="center">
<a href="docs/compat/progress.pt-BR.md">
<picture>
  <source media="(prefers-color-scheme: light)" srcset="docs/assets/status/progress-map-compat-light.svg">
  <img src="docs/assets/status/progress-map-compat.svg" alt="Mapa do hardware Compat: uma célula por bloco emulado do núcleo de compatibilidade do Vita e uma por módulo do firmware 6.61 dele, cada um com a porcentagem medida dos itens de contrato implementados" width="100%">
</picture>
</a>
<br><sub><b>Compat</b> (o núcleo de compatibilidade Allegrex, SceCompat): o VitaSharp roda o firmware 6.61 real dele, então
este mapa mede o hardware emulado que esse firmware usa:
uma célula por bloco e por módulo do firmware, cada uma com a porcentagem de itens de contrato implementados.</sub>
</td>
</tr>
</table>

<details>
<summary>O que as porcentagens significam</summary>

<sub>Porcentagens das funções que o firmware 3.74 exporta para código de usuário (os módulos de usuário dele e as
bibliotecas de syscall dos módulos de kernel) com implementação HLE, não de todas as funções do sistema do PS Vita.
"Imports dos jogos": as funções exportadas que os jogos de teste instalados importam; "imports do sistema": as que só o
software do sistema importa; VitaSDK: as funções de usuário da lista de NIDs do VitaSDK. "Default": funções
implementadas que precisam de um hardware ou serviço que o emulador não tem e devolvem o próprio resultado do firmware
para esse caso (contadas na porcentagem, mostradas à parte). "LLE": funções de bibliotecas que o emulador oferece
carregando e rodando o módulo real que o programa traz (a libsmart/libface do próprio jogo, o libshacccg.suprx que o
usuário extrai do console, o módulo do firmware de uma biblioteca que o emulador carrega para todo importador; também
contadas, mostradas à parte; lista em [`docs/hle/progress.md`](docs/hle/progress.md)). "Exports de kernel": as funções
que os módulos de kernel exportam para outro código de kernel (o que um plugin de kernel pode importar), do censo em
[`docs/hle/kernel-exports.md`](docs/hle/kernel-exports.md). Compat: os itens de contrato (registradores, grupos de
instruções, caminhos de pedidos kermit) que o firmware 6.61 usa em cada bloco emulado, contados como implementados
só enquanto a sonda deles está no código do bloco; a porcentagem de um módulo é sobre os itens dos blocos que ele
usa ([`docs/compat/progress.pt-BR.md`](docs/compat/progress.pt-BR.md)). Atualizado com `build/hle-status.ps1`.</sub>

</details>

## Requisitos

| | Windows | Linux | macOS | Android |
| --- | --- | --- | --- | --- |
| Sistema | Windows 10 ou 11, x64 | distribuição x64 (testada: Debian 12) | Apple silicon (arm64) | Android 8.0 ou mais novo, arm64 |
| GPU | driver Vulkan 1.3 (NVIDIA, AMD ou Intel recentes) | driver Vulkan 1.3 (Mesa ou o do fabricante) e o carregador Vulkan | MoltenVK 1.3 ou mais novo | Vulkan 1.1 ou mais novo |
| Programas extras | nenhum | `libvulkan1` (`sudo apt install libvulkan1 mesa-vulkan-drivers`) | `brew install molten-vk vulkan-loader ffmpeg@8` (ou o Vulkan SDK da LunarG + `brew install ffmpeg@8`) | nenhum |
| CPU | vários núcleos | vários núcleos | vários núcleos | vários núcleos |

O firmware é opcional para a maioria dos jogos ([abaixo](#firmware-e-fontes-do-sistema)). Compilar pelo código tem os
seus próprios requisitos ([Desenvolvimento](#desenvolvimento)).

## Instalação

Todos os pacotes estão na página de **Releases**: versões numeradas e prereleases automáticas `build-<commit>` de todo
build da `main` cujas checagens passaram. Os pacotes não são assinados e nunca incluem firmware.

### Windows

1. Baixe o `VitaSharp-<versão>-win-x64-setup.exe` (instalador) ou o `VitaSharp-<versão>-win-x64.zip`.
2. Rode o instalador, ou descompacte o zip em qualquer pasta.
3. Abra o **VitaSharp** (`VitaSharp.Desktop.exe`). O SmartScreen avisa porque o pacote não é assinado: **Mais
   informações > Executar assim mesmo**.

### Linux

1. Instale o carregador Vulkan e um driver: `sudo apt install libvulkan1 mesa-vulkan-drivers` (Fedora:
   `vulkan-loader mesa-vulkan-drivers`).
2. Baixe o `VitaSharp-<versão>-x86_64.AppImage` (ou o `.tar.gz`).
3. AppImage: `chmod +x VitaSharp-*.AppImage` e rode. Tarball: descompacte e rode `VitaSharp/VitaSharp.Desktop`.

### macOS

1. Instale o Vulkan e o FFmpeg: `brew install molten-vk vulkan-loader ffmpeg@8`. O FFmpeg precisa ser da série 8.x (libavcodec.62), a que o FFmpeg.AutoGen 8.1 usa; no CI, a falta do FFmpeg faz os testes dos decodificadores falharem em vez de serem pulados.
2. Baixe o `VitaSharp-<versão>-osx-arm64.dmg` (ou o `.app.zip`) e arraste o VitaSharp para Aplicativos.
3. O app não é assinado: na primeira vez, clique nele com o botão direito e escolha **Abrir**.

### Android

1. Baixe o `VitaSharp-<versão>-android-arm64.apk` da página de Releases.
2. Abra no celular (permitindo instalar dessa origem) ou rode `adb install -r <apk>`.
3. Na primeira abertura o app pede **"Acesso a todos os arquivos"**: permita, para os seus jogos e saves ficarem na
   pasta visível `.vitasharp` na raiz do armazenamento do celular e continuarem lá se o app for desinstalado.

Os APKs das releases são assinados com a chave fixa do projeto, então um APK mais novo instala por cima do antigo e
mantém os seus dados. Um APK que você mesmo compila, ou de um fork, é assinado com outra chave: aí o Android pede para
desinstalar o app antigo antes. Detalhes do app, das telas e de como compilá-lo: [guia do Android](docs/user-guide.pt-BR.md#android)
e [`docs/android/README.md`](docs/android/README.md).

### Frontends de libretro

O VitaSharp também é um core para frontends de libretro. No RetroArch, por exemplo:

1. Baixe o `vitasharp-libretro.zip` (um arquivo só para Windows, Linux e macOS) na página de releases e descompacte.
2. Copie o core do seu sistema para a pasta `cores`, o arquivo `.info` para `info` e o `PSVUPDAT.PUP` (opcional) para `system`.
3. Instale os seus jogos com o `VitaSharp-Instalador` do seu sistema: escolha uma pasta e depois os arquivos `.pkg` (com a licença), `.vpk` ou `.zip`.
4. Carregue o core VitaSharp e abra o `eboot.bin` do jogo.

Detalhes: [guia do libretro](docs/libretro-install.pt-BR.md).

### Atualizações

Os pacotes do desktop procuram uma versão nova ao abrir (**Configurações > Geral > Atualizações**: liga/desliga, canal,
**Procurar agora**) e podem se atualizar sozinhos; a sua pasta de dados nunca é mexida
([detalhes](docs/user-guide.pt-BR.md#atualizações)).

## Firmware e fontes do sistema

**O que é.** O firmware é o software de sistema do próprio PS Vita. A Sony publica ele como um arquivo de atualização
do sistema, o `PSVUPDAT.PUP`, no site da PlayStation. O VitaSharp nunca o distribui.

**Precisa dele?** A maioria dos jogos roda sem. Instale para ter:

- o **Sistema do Vita** (a tela de bloqueio, a tela inicial e a LiveArea de verdade);
- as bibliotecas do sistema que o VitaSharp não reimplementa (`libSceXml`, `libSceSqlite`, `libSceJson`...), que
  alguns jogos usam;
- as fontes do sistema (do pacote de fontes, abaixo), sem as quais o Sistema do Vita usa uma
  fonte deste aparelho (os textos podem ficar diferentes) e alguns jogos ficam sem texto.

**Como instalar.**

1. Baixe o `PSVUPDAT.PUP` (a atualização do sistema; a versão 3.74 é a testada) no site da PlayStation.
2. No launcher, abra a página **Sistema do Vita** e clique em **Instalar firmware (.PUP)…** (Android: **Ajustes >
   Firmware > Instalar firmware (.PUP)**).
3. Instale também o **pacote de fontes**: **Instalar pacote de fontes (.PUP)...** com o pacote de fontes do firmware da
   Sony, um `.PUP` separado que traz as fontes do sistema (o mesmo arquivo para o qual o guia de início rápido do Vita3K
   aponta). A atualização do sistema não tem fontes: num Vita de verdade elas vêm de fábrica.
4. Clique em **Abrir Sistema do Vita** (ou aperte `Ctrl+H`).

Já tem o Vita3K? **Usar firmware do Vita3K** copia o firmware dele, fontes incluídas, com um clique. Pela linha de
comando: `VitaSharp.Desktop install-firmware <arquivo.PUP>`. Mais (desinstalar, o código de boot do PSP, o que cada
parte faz): [guia do usuário](docs/user-guide.pt-BR.md#firmware).

## Seu primeiro jogo

1. Tire o jogo do seu próprio console: um `.vpk`, um `.pkg` com a licença, ou uma pasta de jogo já descriptografada.
2. No launcher clique em **Instalar pkg / vpk**, ou arraste os arquivos para qualquer tela (Android: **Biblioteca >
   Instalar jogo**).
3. Escolha o que você tem:

   | Você tem | Dê ao launcher |
   | --- | --- |
   | VPK ou zip | o arquivo |
   | PKG | o `.pkg` e a licença: um arquivo `work.bin` / `.rif` ou o texto zRIF colado |
   | Pasta descriptografada | a pasta do jogo |
   | Tema personalizado (uma pasta com `theme.xml`) | a pasta do tema, ou o link do `.zip` dele em **Tema por link**; depois aplique no Sistema do Vita: **Configurações > Tema e fundo > Tema** (os fundos têm de ser PNG de 256 cores) |
   | Tema oficial (`.pkg`, ou a pasta do dump dele) | o `.pkg` ou o link dele em **Tema por link**, e a licença da sua conta; ou a pasta do tema com o `sce_sys/package/work.bin`, instalada como o `.pkg`; depois aplique do mesmo jeito |
   | Tema de desenvolvedor (um `.pkg` feito com as ferramentas do SDK, como muitos temas da comunidade) | o `.pkg` ou o link dele em **Tema por link**; nenhuma licença é pedida (ele traz a própria), mas o firmware do Vita tem de estar instalado, porque o pacote abre com a chave do sistema dele; depois aplique do mesmo jeito |

4. Selecione o jogo e aperte **Jogar**. A primeira abertura de um jogo é mais lenta: os shaders e o código dele são
   preparados e guardados para a próxima vez.

Atualizações e DLC se instalam do mesmo jeito e vão para onde o console guarda. Jogos de PlayStation Mobile, onde fica
cada arquivo e o que acontece numa reinstalação: [guia do usuário](docs/user-guide.pt-BR.md#jogos-e-onde-ficam).

## Controles

Controles USB e Bluetooth (pelo SDL2) funcionam sozinhos, com os botões por posição (o botão de baixo é sempre Cruz) e
giroscópio. Tudo pode ser remapeado em **Configurações > Controles**, por controle
([detalhes](docs/notes/controller-config.md)). No Android há controles na tela; veja o
[guia do Android](docs/user-guide.pt-BR.md#android).

| Tecla | Função |
| --- | --- |
| Setas, `W` `A` `S` `D`, `I` `J` `K` `L` | Direcional, analógico esquerdo, analógico direito |
| `X` ou `Espaço` / `C` / `Z` / `V` | Cruz / Círculo / Quadrado / Triângulo |
| `Q` / `E`, `Enter` / `Backspace` | L / R, Start / Select |
| `Home` | Botão PS |
| `End` | Botão POWER, com ou sem o Sistema do Vita: um toque põe o sistema em modo de espera (a tela apaga com um aviso, o jogo pausa e o som para; o toque seguinte volta ao mesmo ponto e o jogo recebe os callbacks de energia de uma retomada), segurar 2 s abre o menu de energia do sistema (Cancelar / Desligar lado a lado, no idioma do sistema e com os textos do próprio firmware instalado, escolhido com esquerda / direita e o botão de confirmar ou por toque; o modelo PS TV não tem esse menu e desliga; com o Sistema do Vita rodando é o menu do próprio firmware), segurar 4 s desliga (a sessão termina) |
| `+` / `-` do teclado numérico | Botões de volume + / volume -, com ou sem o Sistema do Vita: cada toque muda o volume do sistema em um dos seus 30 passos (segurado: repete depois de 0,6 s), a barra de volume aparece sobre o jogo por 2 s, os dois segurados tiram o som, e o volume fica para a próxima sessão (o `main_volume` do registro); muda toda a saída de áudio (o jogo nunca lê esses botões, como no console) |
| Botão esquerdo / direito do mouse | Toque na tela frontal / no touchpad traseiro |
| `F1` / `Shift+F1` | Resolução interna seguinte / anterior com o jogo rodando (1x, 2x, 3x, 4x; só nesta sessão, com aviso na tela) |
| `F2` / `Shift+F2` | Taxa de quadros seguinte / anterior com o jogo rodando (nativa, fixa em 30, fixa em 60, sem limite) |
| `F3` / `Shift+F3` | MSAA seguinte / anterior com o jogo rodando (nativo, superamostragem 2x, desligado; só nesta sessão, com aviso na tela) |
| `F4` | Modo do mouse: giroscópio (botão do meio), analógico direito, analógico esquerdo ou desligado, salvo por jogo (`Esc` solta o cursor) |
| `F5` / `F7` | Salvar / carregar o estado rápido; `Shift+F5` / `Shift+F7` salvam / carregam no slot escolhido |
| `F6` | Tela de estados por cima do jogo pausado: o slot rápido e os slots 1-9 com o print, a data, o tempo de jogo e a versão; salvar (substituir pergunta antes, mostrando o print antigo e o atual), carregar (com o print grande), apagar (`Del` / Triângulo) |
| `F8` | Inicia / para o **Gravar tudo** (ver [Relatar um bug](#relatar-um-bug)) |
| `Shift+F8` | Durante a gravação: marca o problema (uma marca e um estado salvo daquele momento vão na gravação) |
| `Tab` | Abre / fecha o painel **Ambiente AR virtual** sobre o jogo: liga ou desliga **Ativar cartas VR** neste jogo na hora, e mexe nos cartões ([Cartas VR](docs/ar-cards.pt-BR.md)) |
| `F11` | Tela cheia |
| `P` | Pausa / retoma a emulação |

## Opções principais

As **Configurações** do launcher valem para todos os jogos; a página de um jogo as substitui para aquele jogo. O app
Android tem as mesmas opções, com os mesmos nomes.

| Opção | Onde | O que faz |
| --- | --- | --- |
| Resolução interna | Configurações > Gráficos; a página do jogo; `F1` | Desenha a 1x-4x a resolução do Vita (o Android também 50% e 75%) |
| Taxa de quadros, MSAA | a página do jogo; `F2`, `F3` | Ritmo nativo ou fixo em 30/60/sem limite; MSAA nativo, superamostragem 2x ou desligado |
| Carregar o cache de shaders antes de jogar | Configurações > Gráficos; a página do jogo | Monta os shaders gravados nas sessões anteriores antes de o jogo começar, para evitar engasgos |
| Pré-compilar código ARM | Configurações > Gráficos; a página do jogo | Traduz o código do jogo em todos os núcleos livres antes de ele começar |
| Idioma / Idioma do sistema | Configurações > Geral; a página do jogo | O idioma do launcher (inglês ou português do Brasil) / o idioma que um jogo vê |
| Modelo | Configurações > Emulação | PS Vita portátil (padrão) ou PlayStation TV |
| Teclado e mouse Bluetooth | Configurações > Emulação | Dá o teclado e o mouse do PC aos jogos e apps que os leem (navegador, chat) |
| Ad hoc pela rede local | Configurações > Emulação | Multijogador local com outras instâncias do VitaSharp na mesma rede |
| Ativar cartas VR | Configurações > Emulação; página do jogo (Android: Ajustes > Câmeras; página do jogo; ligada, um botão de cartas na tela do jogo desliga e liga o modo) | Desligada por padrão (nada muda). Ligada, a câmera traseira mostra uma mesa virtual com as suas cartas AR, vista de um Vita virtual que você move, e os sensores de movimento o seguem; coloque as cartas 1 a 6 como `1.png` ... `6.png` na pasta `ar-cards` da [pasta de dados](#onde-ficam-os-seus-dados); `B` ou `5` recentralizam ([Cartas VR](docs/ar-cards.pt-BR.md)) |
| Microfone, Localização | Configurações > Áudio | O que o microfone do Vita ouve; uma posição fixa para apps que perguntam onde o Vita está |
| Pré-gravação | Configurações > Avançado | Guarda os últimos segundos, para o **Gravar tudo** incluir o que aconteceu antes do `F8` |
| Ativar Plugins do Kernel | Configurações > Avançado | Desligada por padrão (firmware puro); ligada, carrega os plugins do seu `config.txt` |
| Kernel do PSP | Configurações > Avançado | Automático (padrão): o kernel do PSP do seu console pelo seu `keys/pcbc.bin` quando existe, senão o próprio do VitaSharp; ou só um dos dois ([notas PSP](docs/notes/psp-compat.pt-BR.md)) |

Todas as opções, com a chave de linha de comando e os detalhes: [guia do usuário](docs/user-guide.pt-BR.md).

## Relatar um bug

O **Gravar tudo** gera um `.zip` com tudo o que é preciso para ver e reproduzir o problema sem o jogo.

1. Opcional, para problemas que passam rápido: ligue a **Pré-gravação** (Configurações > Avançado; Android: menu de
   pausa > **Ajustes**), para a gravação ter também os segundos antes de você apertar a tecla.
2. Durante o jogo aperte **F8** (a barra de título mostra *"● REC | Gravando tudo (F8 para parar)"*). Android: menu
   de pausa > **Gravar tudo**.
3. Jogue até o problema aparecer. Nesse momento aperte **Shift+F8** (Android: menu de pausa > **Marcar o problema**):
   a gravação ganha uma marca e um estado salvo daquele instante.
4. Aperte **F8** de novo (Android: **Parar gravação**). O `.zip` fica na pasta `captures/` da sua
   [pasta de dados](#onde-ficam-os-seus-dados).
5. Abra uma issue no GitHub com o `.zip`, o nome e o title ID do jogo e o que aconteceu. Um print do problema (só a
   imagem) e o `logs/last.log` também ajudam.

O **Gravar tudo** é a única ferramenta de depuração de que você precisa: não há modo de depuração, tecla de
diagnóstico nem dump da GPU separado para ligar. A gravação leva um estado salvo, os controles, todas as imagens com
seus tempos, o dump da GPU, o áudio e o log detalhado (ligado sozinho durante a gravação e a pré-gravação). Ela não
leva nada pessoal: caminhos e nomes de usuário, computador e conta viram marcadores, e nenhum arquivo do jogo, licença
ou chave é copiado. Quem corrige o problema consegue analisar, reexecutar e conferir uma correção sem o jogo e sem os
seus plugins (para desenvolvedores: [`docs/captures.pt-BR.md`](docs/captures.pt-BR.md)).

## Onde ficam os seus dados

| Sistema | Pasta de dados |
| --- | --- |
| Windows | `%APPDATA%\VitaSharp` |
| Linux | `~/.local/share/VitaSharp` |
| macOS | `~/Library/Application Support/VitaSharp` |
| Android | `/sdcard/.vitasharp` (com "Acesso a todos os arquivos"; senão `Android/data/io.github.vitasharp/files`) |

Dentro dela: `fs/` é o armazenamento do Vita (jogos em `fs/ux0/app`, saves em `fs/ux0/user/00/savedata`, firmware em
`fs/os0`, `fs/vs0`...), mais `logs/`, `savestates/`, `captures/` (Gravar tudo), `shadercache/` e `ar-cards/` (as suas cartas VR, `1.png` ... `6.png`). `--data=<pasta>` ou a variável `VITASHARP_DATA` usam outra pasta. Atualizar o VitaSharp nunca muda
essa pasta. Antes de desinstalar o app Android sem "Acesso a todos os arquivos", copie o `fs/ux0/user/00/savedata`
para fora.

**Trocar a pasta de dados.** **Configurações > Avançado > Pasta de dados > Alterar** (Android: **Ajustes >
Armazenamento > Trocar a pasta de dados**) escolhe onde ficam os dados:

| Opção | Onde |
| --- | --- |
| Pasta padrão | a tabela acima |
| Portátil (desktop) | uma pasta `data` ao lado do executável, marcada por um arquivo `portable.txt` ali (como no Dolphin e no PPSSPP); não aparece quando a pasta do executável não pode ser gravada |
| Outra pasta | qualquer pasta, escolhida no seletor de pastas do sistema (Android: uma pasta do armazenamento do celular ou do cartão SD; fora da pasta do próprio app, precisa do "Acesso a todos os arquivos") |

Depois os dados em uso são **copiados** (a pasta antiga fica como está), **movidos** (cada arquivo só sai da pasta
antiga depois que a cópia é conferida; com confirmação antes) ou **não copiados** (a nova pasta é usada como está). O
espaço livre é conferido antes de copiar qualquer coisa, um arquivo que a nova pasta já tem nunca é sobrescrito (os
diferentes são listados e ficam na pasta antiga), e o VitaSharp reinicia na nova pasta. A pasta antiga nunca é
apagada. A escolha fica fora de qualquer pasta de dados: `data-root.txt` em `%LOCALAPPDATA%\VitaSharp` (Windows),
`~/.config/VitaSharp` (Linux, ou `$XDG_CONFIG_HOME/VitaSharp`) ou `~/Library/Preferences/VitaSharp` (macOS); no
Android, nas configurações privadas do app. Se a pasta escolhida não existir ao abrir (um disco desconectado, um cartão
SD removido), o VitaSharp avisa e usa a pasta padrão. `--data` / `VITASHARP_DATA` vencem qualquer escolha, e o
`portable.txt` vence o `data-root.txt`.

## Desenvolvimento

### Compilar e testar

Precisa do [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). O primeiro build baixa o FFmpeg (vídeos
e MP3/AAC) uma vez por usuário para um cache compartilhado, conferido por SHA-256 (`%LOCALAPPDATA%\VitaSharp\cache\ffmpeg`
no Windows, `$XDG_CACHE_HOME/vitasharp/ffmpeg` ou `~/.cache/vitasharp/ffmpeg` no Linux); os outros checkouts e
worktrees copiam de lá. As outras bibliotecas nativas vêm do NuGet. Detalhes:
[development.pt-BR.md](docs/development.pt-BR.md#compilar-e-testar).

```sh
dotnet build -c Release
dotnet run --project src/VitaSharp.Desktop -c Release          # abre o launcher
dotnet run --project src/VitaSharp.Desktop -c Release -- run <TITLEID>   # abre um jogo direto
dotnet test tests/VitaSharp.Tests -c Release --filter "Category!=Slow"  # testes rápidos (sem o fuzz da CPU)
```

Antes de um push rode `build/prepush-check.ps1` (Windows) / `build/prepush-check.sh` (Linux, macOS, Git Bash): sobre
exatamente o que está commitado ele roda a paridade dos scripts, o `--help` dos scripts, o ShellCheck, o estilo do
código, um build com 0 avisos e a suíte `Category!=Slow`; só suba depois de "prepush-check: ok".

O código fica dividido em projetos em `src/`: o núcleo do emulador (`VitaSharp.Core`), o núcleo de compatibilidade que
roda os títulos de PSP e PSone sob o SceCompat do Vita (`VitaSharp.Compat`: Allegrex, dispositivos dele, GE), a base que
os dois usam (`VitaSharp.Common`: primitivas de save state), o tradutor de shaders
(`VitaSharp.Gxm.Shader`, shaders do Vita para SPIR-V, compila sozinho), o renderizador Vulkan, o app Desktop e o app
Android (`VitaSharp.Mobile.Core` + `VitaSharp.Android`); a lista está em
[development.pt-BR.md](docs/development.pt-BR.md#compilar-e-testar).

O resto para quem contribui está em [`docs/development.pt-BR.md`](docs/development.pt-BR.md): a linha de comando, os
pacotes, os requisitos dos testes por sistema, o estilo de código, as opções de desenvolvedor e o processo de release.
Também: [ferramentas de desenvolvimento](docs/notes/developer-tools.md), o [build do app Android](docs/android/README.md#building),
as especificações das funções do sistema em [`docs/hle`](docs/hle/README.md).
Para ver no PC os caminhos lentos do celular, `build/phone-profile.ps1` / `.sh` roda o build Native AOT com o perfil
celular ([cpu-phases.pt-BR.md](docs/notes/cpu-phases.pt-BR.md#reproduzir-o-tempo-do-celular-no-pc-o-perfil-celular)).
Para achar por bisseção, sem compilar, o merge que causou um problema, `build/keep-build.sh` / `.ps1` guarda fora do
repositório o executável do desktop de cada merge na main, por commit ([kept-builds.md](docs/notes/kept-builds.md)).

## Licença e créditos

Licença **GPL v3** ([LICENSE](LICENSE)); componentes de terceiros mantêm as suas. PlayStation e PS Vita são marcas da
Sony Interactive Entertainment; o VitaSharp não tem ligação com a Sony.

O VitaSharp se apoia no trabalho da comunidade do Vita: [Vita3K](https://github.com/Vita3K/Vita3K) (referência de
comportamento, NIDs, modelo de registradores USSE), [VitaSDK](https://vitasdk.org/) e vita-headers, a
wiki de desenvolvimento do PS Vita, [PPSSPP](https://www.ppsspp.org/) (referência de
comportamento da CPU do PSP; as tabelas do interpolador da VFPU e a do recíproco do GE, GPL-2.0-or-later,
[third_party/ppsspp](third_party/ppsspp/README.md)), [pspautotests](https://github.com/hrydgard/pspautotests)
(resultados do hardware do PSP usados pelos testes) e [RPCN](https://github.com/RipleyTom/rpcn).

Componentes de terceiros:

| Componente | Usado para | Licença |
| --- | --- | --- |
| [Silk.NET](https://github.com/dotnet/Silk.NET) | bindings de Vulkan, OpenAL, SDL2 e janelas | MIT |
| [OpenAL Soft](https://openal-soft.org/), [SDL2](https://www.libsdl.org/) | som e microfone, controles (bibliotecas nativas) | LGPL-2.0-or-later, zlib |
| [Avalonia](https://avaloniaui.net/) | o launcher do desktop | MIT |
| [.NET MAUI](https://github.com/dotnet/maui), [MauiReactor](https://github.com/adospace/reactorui-maui) | o app Android | MIT |
| [FFmpeg](https://ffmpeg.org/) pelo FFmpeg.AutoGen | decodificação de vídeo e MP3/AAC (baixado no build) | LGPL |
| [VGAudio](https://github.com/Thealexbarney/VGAudio) | decodificador ATRAC9 | MIT |
| [SQLite](https://sqlite.org/) pelo [SQLitePCLRaw](https://github.com/ericsink/SQLitePCL.raw) | as bases de dados do sistema | domínio público, Apache-2.0 |
| [Iced](https://github.com/icedland/iced) | geração de código x86-64 do JIT | MIT |
| [ZstdSharp](https://github.com/oleg-st/ZstdSharp) | a compressão rápida do GPU dump enquanto uma captura F8 grava (porte gerenciado do Zstandard) | MIT |
| [libadrenotools](https://github.com/bylaws/libadrenotools) | drivers de GPU próprios no Android | BSD-2-Clause |
| GC independente do [runtime do .NET](https://github.com/dotnet/runtime) (`libclrgc.so`) | a variante opcional de GC por segmentos do build Android, fora do APK padrão (compilada por `build/build-android-clrgc`, [GC variants](docs/android/README.md#runtime-and-cpu-backends)) | MIT |
| [FlashCap](https://github.com/kekyo/FlashCap), [StbTrueTypeSharp](https://github.com/StbSharp/StbTrueTypeSharp) | as câmeras do PC, o rasterizador das fontes do sistema | veja cada projeto |
| [Unicorn](https://www.unicorn-engine.org/) | CPU ARM de referência para os testes e a comparação lockstep | GPL-2.0 |
| [Inter](https://rsms.me/inter/), [Sora](https://fonts.google.com/specimen/Sora) | as fontes do app Android; a Inter também é a do core libretro | SIL OFL 1.1 |
