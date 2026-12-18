<!-- pair: psp-compat.md sha256=7dd3b37037f8cee170d8f0838891258c41aec727459f770a78776bc1d51119aa -->
# Núcleo de compatibilidade PSP (SceCompat, ScePspemu, Allegrex)

*English: [psp-compat.md](psp-compat.md).*

Nota de estudo e desenho para rodar títulos de PSP e PSone pelo emulador de PSP do próprio Vita (`vs0:app/NPXS10028`,
ScePspemu) em cima do núcleo de compatibilidade de verdade, como num Vita real.
Código de produto até agora: o interpretador do Allegrex (abaixo). Fontes: o
`SceCompat` do FW 3.74 (bootimage), o `NPXS10028/eboot.bin`, o `pcbc.skprx` e o `pcff.skprx` descompilados ou
inspecionados com as ferramentas locais de RE (`%LOCALAPPDATA%\VitaSharpTools\fw374`, só estudo, nada copiado), o
código da camada de compat (GPL-3), as notas do VitaMips (Hykem) e o HLE atual (`src/VitaSharp.Core/Hle/Modules/Compat.cs`).
As páginas da psdevwiki recusam acesso automático; leia à mão quando um ponto abaixo diz "a confirmar".

## Como o Vita faz

O SoC do Vita tem um núcleo MIPS compatível com o Allegrex do PSP. Ele roda o código do PSP nativamente: um código de
boot pequeno (`pcbc`) e um kernel de PSP 6.6x (`pcff`, uma imagem do flash0 cujos drivers são os módulos `kermit_*`).
Tudo o que o PSP faria pelo próprio hardware (Memory Stick, flash, áudio, os codecs do Media Engine, Wi-Fi, USB,
energia, OSK, diálogos) os drivers kermit mandam como **pedidos** para o lado ARM, onde o ScePspemu (código ARM de
usuário, que já roda em LLE no VitaSharp) atende com as APIs do Vita. O `SceCompat` (kernel ARM) é a ponte: é dono da
memória que o núcleo MIPS enxerga, carrega o firmware, liga e desliga o núcleo e passa pedidos, respostas e
interrupções por uma SRAM compartilhada e uma caixa de correio (mailbox). Títulos de PSone seguem o mesmo caminho (o
emulador `pops` do lado PSP, com ajuda do ScePspemu na tela e no áudio); o PocketStation é emulado no lado ARM pelo
ScePspemu.

Provas de que o núcleo de compatibilidade é MIPS (a nota do plano de trabalho de 10/11 dizia "um núcleo ARM", o que está
errado):

- A camada de compat, depois que o núcleo avisa que subiu, troca a palavra no endereço de usuário `0x70602D70` (janela +
  `0x602D70`, dentro da área onde o `pcbc` é carregado) por `0x0E3F0000`, a codificação MIPS de `jal 0x88FC0000`.
- O VitaMips põe o próprio código de boot em `0x88600000` do PSP (janela + `0x600000`, o lugar do `pcbc`) e o inicia
  com `sceCompatStart`.
- O ScePspemu não tem threads de emulação de GE nem de CPU; as threads dele são os servidores "Remote"
  (`ScePspemuRemoteMsfs`, `...Flashfs`, `...Me`, `...AudioOut...`, `...Net`, `...Usb`, `...Osk`, `...Dmacplus`) dos
  pedidos kermit.

## 1. O que o SceCompat 3.74 faz

### Memória

| Item | Valor | Observações |
|---|---|---|
| Janela (`sceCompatAllocCdramWithHole`) | 64 MB, vistos pelo PSP em `0x88000000` | três blocos de 32/16/16 MB, cada um alocado cached, uncached e como CDRAM do kernel; o do meio fica sem mapeamento (o "buraco", PSP `0x8A000000`-`0x8B000000`); o último tem de ficar em base + `0x3000000` (senão `0x80010078`). O VitaSharp monta igual, pelos imports de sysmem do SceCompat: as vistas uncached e do kernel são blocos espelho (a mesma memória, mapeada de novo na janela de apelidos do sysmem `0x50000000`-`0x60000000`), e as páginas do buraco dão data abort no acesso (sem tratador de data abort, como qualquer página não mapeada, leem e gravam memória comum; as partes livres da janela de apelidos também, nunca um crash do host) |
| Janelas de endereço do Allegrex | `SceGrabForDriver_E9C25A28(i, paddr)` para i = 0..3, com o bit 0 de paddr ligado | 0: base, 1 e 2: base + `0x1000000`, 3: base + `0x3000000` (a camada de compat reescreve a janela 2 para dar ao PSP os 16 MB extras do buraco) |
| Código de boot `pcbc` | CDRAM + `0x600000` (PSP `0x88600000`), até `0xA00000` | `os0:kd/pcbc.skprx`, `SceSblPcbcBin`, `0x5CE0` bytes |
| Pacote do flash0 `pcff` | CDRAM + `0x3000000` (PSP `0x8B000000`), até `0x2000000` | `vs0:app/NPXS10028/pcff.skprx`, `SceSblPcffBin`, `0x920000` bytes: uma tabela {nome, buffer, tamanho} com ponteiros do PSP, depois os arquivos |
| Semente aleatória | CDRAM + `0x3FFF00` (PSP `0x883FFF00`), 4 bytes | de `SceSblSsMgrForDriver_4F9BFBE5` (número aleatório) quando a janela é alocada |
| Palavra do aperto de mão de boot/suspensão | CDRAM + `0x3D78000` (PSP `0x8BD78000`) | estados 1 (núcleo pronto), 2 (ARM confirmou), 3 (núcleo rodando), 0 (parado) |
| Área de depuração | CDRAM + `0x3D80000`, `0x40000` | mapeada para o Deci2p no start (unidades de desenvolvimento) |
| Scratchpad / VRAM do PSP | PSP `0x8BD00000` / `0x8BE00000` | nomes da camada de compat para o topo da janela 3 |
| `SceCompatMailbox` | físico ARM `0xE5070000`, `0x1000` | campainhas: escrever `0xFFFFFFFF` em `+0x80 + n*4` e depois em `+n*4` sinaliza a linha n ao núcleo e a confirma |
| `SceCompatSharedSram` | físico ARM `0xE8100000`, `0x1000`; PSP `0xBFC00000` | o bloco compartilhado abaixo |
| `SceCompatLCDDMA` | físico ARM `0xE5071000`, `0x1000` | o DMA do LCD que copia o framebuffer do PSP (480x272, passo de `0x800` bytes) para o bloco de framebuffer do Vita (`0x88000` bytes) |
| Bloco "dat" | `0x1038` bytes no SceCompat | preenchido no start por `SceNpDrmForDriver_D91C3BCE`; `0x1038` é o tamanho do `act.dat` (a ativação que o npdrm do lado PSP lê por `sceCompatDatRead`) |

Deslocamentos na SRAM compartilhada (visão ARM `+x` = PSP `0xBFC00000 + x`):

| Deslocamento | Uso |
|---|---|
| `0x100`, `0x104`, `0x108`, `0x170`..`0x188`, `0x10C`..`0x114` | registradores compartilhados de 32 bits: `sceCompatWriteShared32(0x80..0x88)` escreve `0x100/0x104/0x108/0x170/0x174/0x178/0x17C/0x180/0x184`; `sceCompatReadShared32(0..7, exceto 3)` lê `0x100/0x170/0x17C/-/0x10C/0x110/0x114/0x188` |
| `0x120`..`0x128`, `0x140` | `sceCompatWriteSharedCtrl`: as três palavras do controle, depois a primeira de novo em `0x140` (escrita por último, a marca de "dado novo") |
| `0x800 + i*8` | entradas de comando que o núcleo posta (IRQ `0x44+i`): palavra 0, 16 bits altos = canal (< 16), palavra 1 = o endereço do pedido no PSP |
| `0x804 + k*8` | a entrada seguinte, relida quando a fila de um canal estourou |
| `0x840 + c*0x20` | respostas (`sceCompatReturnValueEx(c < 3, value[2])`): o valor, as palavras de semáforo/resposta do pedido, depois a campainha `c + 7` |
| `0x8C0 + n*8` | interrupções virtuais (`sceCompatInterrupt(n = 1..15)`): o SceCompat espera até 1 s o lugar ficar 0, escreve 1, toca a campainha `n + 0x10` |

### Interrupções e threads (`module_start`)

- IRQ `0x44`-`0x46` ("SceCompat0c".."2c"): o núcleo postou um pedido. O tratador lê a entrada da SRAM compartilhada,
  põe o endereço do pedido no anel do canal (16 canais x 16 entradas; anel cheio: marca de estouro) e confirma a
  campainha. Dezesseis semáforos "SceCompatHandler%d"/"SceCompatVirtualHandler" acordam quem espera em cada canal.
- IRQ `0x47`-`0x49` ("SceCompat0r".."2r"): o núcleo respondeu; sinalizam os semáforos em que `sceCompatWaitIntr(0..2)`
  espera.
- IRQ `0x4A` ("SceCompatLcdc"): o vsync do controlador do LCD; `sceCompatLCDCSync` espera por ele (pela linha de
  varredura da tela: linhas `0x1E6`/`0x226`/`1000`/`0x28A` conforme a saída).
- Um tratador de suspensão (`SceKernelSuspendForDriver_04C05D10`) e um de eventos de processo (tabela {exit, kill,
  stop}: exit e kill param o núcleo). A entrada **stop** (0x81001a8c) age no evento stop do dono com o tipo `0x400`, o
  aviso que o processmgr manda primeiro quando suspende um processo (antes de `0x200`/`0x800`/`0x1000`; processmgr
  3.74 0x810000f4). Primeiro os semáforos do `sceCompatSetSuspendSema`: o de suspensão é sinalizado e, se deu certo,
  espera-se o de retomada (o trabalho de suspensão do próprio ScePspemu roda nesse meio). Com o núcleo rodando e um
  bloco de framebuffer, o DMA do LCD fecha o quadro (`+0xBC` = `0x1000000` até o bit 24 ler 1, 5 s), para (`+0` = 1
  até `+8` ler 0), o estado dele é limpo (`+0xBC` = `0x11100000` até ler 0) e a tela perde o framebuffer no próximo
  vblank (`ksceDisplaySetFrameBuf(NULL, 1)`; um erro deixa o núcleo rodando); um núcleo que não passou do aperto de
  mão do boot não é suspenso. Depois toca a interrupção virtual 10 (energia), espera até 30 s a palavra do aperto de
  mão ler 1, zera-a e lê o token de retomada do núcleo na SRAM compartilhada `+0x1FC`. Um token quer dizer que o
  kernel do PSP salvou o estado: o núcleo para (Grab liberado, clock 0, estado 1) e o token fica para o
  `sceCompatSuspendResume(1)`, que toma o núcleo de novo, manda o comando seguro `0x10006` com o token, roda o caminho
  do start (ativação e licença) e o aperto de mão 1-2-3 do boot. Sem token, o núcleo continua rodando. Todo aviso do
  dono termina pondo de novo o modo de espaço de cor da tela que o SceAVConfig deu (`ksceDisplaySetColorSpaceMode(0,
  modo)`). O VitaSharp faz tudo isso (`Compat.OnProcessEvent`, `ProcessEvents.StopNotice`; o `CompatLcdDma.EndFrame`
  espera a cópia de quadro em andamento, e o bloco fica com a última imagem inteira); o `compat_core.txt` da captura F8
  tem a linha `suspend:` (avisos, o que o último fez, o token, os semáforos).

### Exports (SceCompat; toda entrada confere que quem chama é programa do sistema: `0x80010058`)

| Export | O que faz |
|---|---|
| `sceCompatAllocCdramWithHole(out[2])` | aloca a janela acima (uma vez: `0x80010078`), guarda a thread dona (os outros: `0x8002F001`) |
| `sceCompatCache(op 1/2/3, addr, size)` | invalida / limpa / limpa+invalida o cache na janela, linhas de 64 bytes |
| `sceCompatInitEx(bootParam)` | limpa os anéis de pedidos; solta as janelas do Grab e as mapeia de novo; o `SceSblFwLoader` carrega o `pcff` em CDRAM + `0x3000000` e o `pcbc` em CDRAM + `0x600000` (decifrados pelo processador seguro), grava o cache; escreve a semente; liga o clock do núcleo (`ScePowerForDriver_FFC84E69(0x14D)`, 333 MHz); `SceGrabForDriver_072B8D93(bootParam)` pega o núcleo; comando seguro `0x10006` (abaixo) |
| `sceCompatStart()` | mapeia o Deci2p; preenche o bloco "dat" (ativação; o erro dela volta, salvo em unidade DEX); confere o rif de `sceCompatSetRif` (`SceNpDrmForDriver_DACB71F4`, numa pilha do kernel), inválido e não DEX: `0x8001000D`; `SceGrabForDriver_379130B2` tira o núcleo do reset; programa o DMA do LCD quando há bloco de framebuffer; estado 2 (rodando). Se falha, roda o caminho de parada |
| `sceCompatWaitSpecialRequest(1)` | aperto de mão de boot: lê a palavra em `0x8BD78000` até ser 1 (5 s, senão `0x80028005`); comando seguro `0x30006`; desmascara as campainhas `0x40`-`0x5F` exceto `0x41` e `0x4E`; escreve 2 e espera 3 (5 s), depois 0. `2`/`3`: apertos de mão de suspensão/retomada (30 s) |
| `sceCompatWaitAndGetRequest(canal < 16, tipo < 3)` | espera o semáforo do canal e tira do anel; devolve o endereço do pedido (>> 1; os 26 bits baixos localizam o pedido de 0x80 bytes na janela, invalidado antes de voltar); vazio: `0x80010016` |
| `sceCompatReturnValueEx(c < 3, value[2])` | escreve a resposta (SRAM compartilhada `0x840 + c*0x20`) e toca a campainha `c + 7`; núcleo não iniciado: `0x80027205` |
| `sceCompatInterrupt(1..15)` | interrupção virtual para o núcleo (lugar `0x8C0`, campainha `n + 0x10`); sem núcleo: `0x80010086` |
| `sceCompatWaitIntr(0..2)` | espera uma interrupção de resposta (IRQ `0x47`-`0x49`) |
| `sceCompatRead/WriteShared32`, `sceCompatWriteSharedCtrl` | os registradores compartilhados acima |
| `sceCompatStop`, `sceCompatUninit`, `sceCompatGetStatus` | parar (trava de 5 s, `SceGrabForDriver_F13C63DD`, clock 0, estado 1); soltar o framebuffer; estado 0/1/2 |
| `sceCompatSuspendResume(1)` | retoma um núcleo suspenso: Grab, clock, comando seguro `0x10006` com o token guardado, start, aperto de mão 1-2-3; nada para retomar: `0x8001008D` |
| `sceCompatFrameBufferInit`, `sceCompatSetDisplayConfig`, `sceCompatLCDCSync`, `sceCompatGetPrimaryHead`, `sceCompatAvailableColorSpaceSetting` | a tela: o bloco do framebuffer, `ksceDisplaySetFrameBuf` 480x272 passo 512 (wide: `0x100000`), o vsync do PSP |
| `sceCompatDatRead`, `sceCompatSetRif`, `sceCompatIdStorageLookup`, `sceCompatGetDevInf`, `sceCompatGetCurrentSecureTick`, `sceCompatGet/SetUpdateState`, `sceCompatGetPeripheralState`, `sceCompatGetPspSystemSoftwareVersion` (`0x295`), `sceCompatGetTitleList`, `sceCompatSetSuspendSema`, `sceCompatCheckPocketStation`, `sceCompatIsPocketStationTitle` | serviços que não dependem do núcleo (o `Compat.cs` já segue) |

### Processador seguro (`os0:sm/compat_sm.self`)

O SceCompat carrega o `compat_sm` para cada comando (`SceSblSmCommForKernel_7863A0CC`, com um parâmetro de `0x90`
bytes do módulo), manda um comando e o para de novo:

- `0x10006` (argumento: 0 no InitEx, o token de retomada na retomada): logo depois de pegar o núcleo. Nome
  desconhecido (a confirmar na psdevwiki); pela posição, prepara a memória protegida do núcleo para o boot.
- `0x30006`: a camada de compat chama essa função de `sceCompatSecSetSSRAMAcl`: define o controle de acesso da SRAM
  compartilhada quando o núcleo avisa "pronto" (estado 1 do aperto de mão), antes de o lado ARM responder.

Nenhum dos dois devolve dados ao SceCompat além de uma palavra de status; no VitaSharp os dois viram "status 0" na
emulação do serviço do SM, sem criptografia.

### Protocolo com o ScePspemu

O ScePspemu cria uma thread por canal kermit e repete `sceCompatWaitAndGetRequest(modo)` → converte o endereço →
atende → `sceCompatReturnValueEx`. Um pedido tem 0x80 bytes: `cmd`, o id do semáforo do PSP, o endereço no PSP da
resposta de 64 bits, depois 14 argumentos de 64 bits. Canais (`KermitModes` da camada de compat): 3 msfs (Memory Stick),
4 flashfs, 5 saída de áudio, 6 ME (os codecs do Media Engine rodam no lado ARM), 7 lowio, 8 PocketStation / USB
PSPCM, 9 periféricos, 10 WLAN, 11 entrada de áudio, 12 USB, 13 utilitários, 14-15 extras (a camada de compat usa o 15).
Interrupções virtuais para o núcleo (`sceCompatInterrupt`): 1-3 áudio, 4-6 DMA do ME, 7-8 WLAN, 9 impose, 10 energia,
12 GPS USB, 13 USB PSPCM. Controle: o ScePspemu escreve o pad a cada quadro com `sceCompatWriteSharedCtrl`. Tela: o
PSP desenha na VRAM dele, o DMA do LCD copia o framebuffer para o `ScePspemuFrameBuffer` e o ScePspemu mostra com
`sceDisplaySetFrameBufForCompat`/`sceCompatSetDisplayConfig`. Áudio: o `kermit_audio` posta PCM no canal 5 e o
ScePspemu toca com `sceAudioOut`.

### Ordem de boot vista no VitaSharp

O ScePspemu de verdade já roda até `sceCompatInitEx(1)` (log: `SceCompat: InitEx(1): the PSP compat core is not
emulated`): escolheu 444 MHz, criou as threads, iniciou o GXM, pegou a janela, limpou as duas metades
(`sceCompatCache`), registrou os semáforos de suspensão e o framebuffer. Depois do InitEx ele chama `sceCompatStart`,
depois `sceCompatWaitSpecialRequest(1)`, e inicia as threads de pedidos.

## 2. O que o lado Allegrex precisa

- **CPU:** a ISA do Allegrex: núcleo inteiro MIPS32 da família R4000 sem as instruções de 64 bits, mais os acréscimos
  do Allegrex (`clz/clo`, `min/max`, `madd/msub(u)`, `ext/ins`, `seb/seh`, `wsbh/wsbw`, `bitrev`, `movz/movn`, `rotr`,
  `halt`, `mfic/mtic`), a FPU de precisão simples (COP1), o COP0 (status, cause, EPC, exceções, interrupções,
  instruções de cache) e a **VFPU** (COP2: 128 registradores como matrizes 4x4, prefixos, as instruções
  transcendentais e de conversão; resultado exato bit a bit importa para os jogos). Little endian, endereçamento
  físico de 32 bits por segmentos fixos (espelhos `0x0`/`0x4`/`0x8`/`0xA`), sem TLB.
- **Media Engine:** não precisa. O firmware kermit manda o trabalho do ME (`kermit_me_wrapper`) para o ScePspemu no
  lado ARM.
- **GE (gráficos):** hardware de compatibilidade do SoC, programado pelo próprio `ge.prx` do PSP; veja "O GE" abaixo.
  O VitaSharp precisa de uma implementação do GE (listas de exibição, decodificação de vértices, rasterização em
  Vulkan, VRAM na janela + `0x3E00000`). É a maior parte do trabalho.
- **Outro hardware do lado PSP que o kernel kermit toca:** controlador de interrupções, timer do sistema, controlador
  de DMA (`dmacman`), a mailbox e a SRAM compartilhada acima, o controlador do LCD, controle de cache; e o serviço de
  criptografia KIRK (o memlmd decifra cada módulo `~PSP` do flash0 e dos jogos). O conjunto exato de registradores
  sai do trace do boot (um log de "MMIO desconhecido" na fase 3 abaixo), não de palpite.
- **O que roda nele:** o `pcbc` (o código de boot em `0x88600000`), que inicia o kernel do PSP a partir do pacote
  `pcff` em `0x8B000000` (`loadcore`, `sysmem`, os drivers `kermit_*`, `init`, depois a VSH ou o jogo pelo
  `loadexec`). Com a camada de compat, os patches dele (rodando como código de terceiro, sem mudança) trocam pelo flash0
  6.61 que o instalador dele extraiu do `661.PBP` (do lado PSP, com o `libpsardumper`) em `ux0:app/PSPEMUCFW/flash0`,
  e acrescentam `systemctrl`/`inferno`/`popcorn`.

### O interpretador do Allegrex no VitaSharp

`src/VitaSharp.Core/Compat/Allegrex` (`AllegrexCore` sobre um `IAllegrexBus` que recebe endereços físicos do PSP,
`endereço & 0x1FFFFFFF`): a ISA inteira com os acréscimos do Allegrex, delay slots e branch-likely, as exceções por
EBase (`0xBFC00200` com Status.BEV ligado), o COP0 (Status, Cause, EPC, ErrorEPC, EBase, BadVAddr, Count, o código do
syscall, o id da CPU, os registradores de controle de cfc0/ctc0), as linhas de interrupção Cause.IP0..IP7 (o
controlador de interrupções do PSP é a IP2) tomadas com Status.IE ou `mtic`, o halt, e syscall/break oferecidos
primeiro ao host. Os resultados que o MIPS32 deixa imprevisíveis seguem as notas do PPSSPP conferidas no hardware
(pspautotests): divisão por zero, `0x80000000 / -1`, a decodificação parcial de rotr/rotrv e do grupo
seb/seh/wsbh/wsbw/bitrev, `ins` com msb < pos, o estado de reset. Testes: `tests/VitaSharp.Tests/Allegrex*Tests.cs`.

A FPU (COP1) calcula cada resultado exato em software para os quatro modos de arredondamento do FCR31, sem depender do
modo da FPU do host, com as cinco causas, flags e enables IEEE (uma habilitada toma o ExcCode 15), o `0x7FC00000` do
PSP para NaNs gerados e a regra dele de flush-to-zero (o FS zera resultados, pequenez antes do arredondamento, nunca
as entradas). A VFPU (COP2) está completa: as visões S/C/R/M/E dos registradores, os prefixos com o alcance de cada
instrução, todos os opcodes, a aritmética dela (arredonda para o mais próximo, denormais como zeros, NaNs sem payload
`0x7F800001`), o produto escalar exato, e `vrcp`/`vrsq`/`vsqrt`/`vsin`/`vcos`/`vasin`/`vexp2`/`vlog2` pelas tabelas
do interpolador do hardware ([third_party/ppsspp](../../third_party/ppsspp/README.md)); elas e o gerador aleatório
batem bit a bit com saídas gravadas num PSP (pspautotests `cpu/vfpu/exact`, `cpu/vfpu/vrnd`). O Count do COP0 chegando
ao Compare liga o Cause.IP7.

Três pontos não têm teste de hardware conhecido; o VitaSharp segue a arquitetura MIPS32, que o Allegrex implementa:

- `add`, `addi` e `sub` disparam a exceção de overflow (o PPSSPP e o Jpcsp tratam como `addu`/`subu`).
- `di`/`ei` (`mfmc0`) funcionam como no MIPS32 release 2: rt = Status, depois Status.IE = o bit sc da instrução.
- Uma interrupção pode ser tomada com um delay slot a seguir: EPC = o branch, Cause.BD ligado (o PPSSPP só confere
  fora do slot).

### O hardware do lado PSP no VitaSharp

`src/VitaSharp.Core/Compat/Psp` (`PspHardware`, um `IPspMmioDevice` por bloco de registradores, no `PspBus` para todo
endereço que não é RAM, a SRAM compartilhada ou a mailbox; testes: `tests/VitaSharp.Tests/Psp*Tests.cs`, programas
MIPS sintéticos no interpretador). No Vita o lado PSP mantém os blocos centrais do Tachyon que o próprio kernel do PSP
controla; o que os drivers kermit substituem (Memory Stick, flash, áudio, ME, Wi-Fi, USB, energia) vai para o ARM
como pedidos e não tem bloco do lado PSP aqui. Quais dos blocos abaixo o núcleo de compatibilidade tem de fato, o
trace do boot confirma.

| Bloco (endereço PSP) | O que faz | Fontes |
|---|---|---|
| Controlador de interrupções (`0xBC300000`, `0x00`-`0x2C`) | 64 linhas (números do `IntrManager` do Jpcsp) em três grupos de {pendentes mascarados, pendentes brutos, habilitação}: `0x00`/`0x04`/`0x08` linhas 0-31; `0x10`/`0x14`/`0x18` linhas 32-63 sem 38, 39, 46, 47 (bits 6, 7, 14, 15 leem 0); `0x20`/`0x24`/`0x28` essas quatro nos bits 0-3. Os dispositivos seguram a linha até a confirmação no próprio dispositivo; as fontes travadas (vblank 30, codec do ME 31) se confirmam gravando o bit em `0x00`. Saída: IP2. As campainhas da mailbox (`0x40`-`0x5F`, acima) também seguram o IP2 até o número de interrupção delas ser conhecido | uOFW `interruptman/start.S`, Jpcsp `MMIOHandlerInterruptMan` |
| Timers de hardware (`0xBC500000`, 4 x `0x10`, visões em `+0x100`) | status: ciclo (bits 0-21), habilitação da interrupção (22), contando (23), bit 31 zera os estouros junto com a partida; períodos completos desde a última leitura nos bits 24-31, a leitura do status é a confirmação; `+4` o que falta do período; `+8`/`+C` o prescaler sobre 48 MHz; interrupções 15-18 | uOFW `systimer.c`, Jpcsp `MMIOHandlerTimer` |
| Tempo do sistema (`0xBC600000`) | a contagem de 1 MHz (`+0`), o alarme (`+4`): interrupção 19 quando a contagem chega nele, mantida até a próxima gravação do alarme | Jpcsp `MMIOHandlerSystemTime` |
| Controladores de DMA (`0xBC900000` canais 0-7, interrupção 22; `0xBCA00000` 8-15, interrupção 23) | o banco de registradores do PL080 da ARM: status/limpeza das interrupções (`0x00`-`0x18`), canais habilitados, configuração (`0x30` bit 0), canais em `0x100 + n*0x20` {origem, destino, item da lista, controle, configuração}; itens e listas memória-memória rodam na hora, a interrupção de fim por item (bit 31 do controle) passa pela máscara do canal (bit 15 da configuração); fluxo por periférico espera (ainda não há periférico do lado PSP) | ARM DDI 0196 (TRM do PL080), uOFW `dmacman.c` (`0xC001` = Enable/IE/ITC), Jpcsp `DmacProcessor`/`DmacThread` |
| Controle do sistema (`0xBC100000`, `0x104` bytes) | bits de reset, clock de barramento, clock e IO de cada bloco, seleções de clock, tamanho da RAM e versão do chip (`0x40`), PLL (`0x68`, bit 7), estado USB/MS (`0x80`, nada conectado), fuse id (`0x90`-`0x98`); a borda 0→1 do bit SC de reset pede um reset da CPU. Versão do chip e fuses do núcleo: desconhecidos, 0 | Jpcsp `MMIOHandlerSystemControl` |
| GE (`0xBD400000`, controlador da EDRAM `0xBD500000`) | o `GeEngine` da seção do GE abaixo atrás das duas regiões (`PspGeDevice`), a linha dele na interrupção 25; reset: o bit de reset do GE e nenhuma interrupção aceita. Só quando o barramento também é a memória do GE (o `PspBus` dá a ele vistas contíguas da RAM, VRAM e scratchpad) | uofw `hardware.h` |
| Razões de clock CPU/barramento (`0xBC200000`) | duas razões de 9/9 bits, guardadas | Jpcsp `MMIOHandlerCpuBusFrequency` |
| Controlador DDR (`0xBD000000`) | o flush que o driver kermit espera antes de tocar o ARM: `+4` = buffers termina na hora (lê 0), `+0` lê o último terminado (inferido do `sceKermitWait` da camada de compat) | Jpcsp `MMIOHandlerDdr`, camada de compat `cef/binary/main.c` |
| Controlador de display (`0xBE740000`) | o tempo da varredura: clock de pixel de 9 MHz, 525 pixels x 286 linhas (59,94 Hz), o vblank a partir da linha 272 na interrupção travada 30; `+4` a linha (uma gravação reinicia o tempo), `+8` os vblanks; ativo desde o reset | Jpcsp `MMIOHandlerDisplayController`/`MMIOHandlerLcdc`, PSP IPL SDK `display.c` |
| Canal de scan-out do DMACplus (`0xBC800100`) | a imagem que o LCD lê: endereço, formato de pixel (565/5551/4444/8888), largura, stride, scan-out ligado | PSP IPL SDK `dmacplus.c` |
| KIRK (`0xBDE00000`, interrupção 24) | o motor criptográfico que o memlmd e os módulos de DRM usam: assinatura "KIRK", versão "0010", comando `+0x10`, origem/destino `+0x2C`/`+0x30`, início `+0x0C` (1 = fase 1), estado `+0x1C` (bit 0 pronto), resultado `+0x14`, `+0x28` = 1 confirma a interrupção. Comandos 1 (cabeçalho privado: as chaves AES e CMAC embrulhadas pela chave kirk1, os dois AES-CMAC conferidos, AES-128-CBC IV 0), 4/7 (AES-CBC IV 0 com a chave da semente), 10, 11 (SHA-1), 14 (aleatório, determinístico a partir do reset), 15; as variantes com chave do fuse/do usuário, o DNAS e o grupo ECDSA respondem "operação inválida". Um comando termina na hora, no tempo do núcleo. Chaves: veja "KIRK" abaixo | Jpcsp `MMIOHandlerKirk`, libkirk `kirk_engine.h` (comandos e códigos de resultado), RFC 4493 |

Tempo: os blocos andam no tempo do próprio núcleo (`CompatCoreRunner.CoreTimeNs`: ciclos no clock de compatibilidade
mais o tempo em halt), nunca no relógio do host; o runner os avança a cada fatia e acorda um núcleo em halt no próximo
evento deles (o timer Count/Compare do COP0, IP7, é do próprio interpretador).

### KIRK

Decisão (29/11/2026): o KIRK é hardware do núcleo de compatibilidade (o kernel do pcff traz o `memlmd`/`semaphore`
do próprio PSP, que programam `0xBDE00000` direto; nenhum canal kermit nem comando do `compat_sm` leva trabalho do
KIRK, e o `libpsardumper` da camada de compat, do lado PSP, decifra o `661.PBP` pelo mesmo motor), então o VitaSharp emula o
motor (`src/VitaSharp.Compat/Psp/PspKirk.cs`, C# próprio; as chaves publicadas do PSP são informação pública,
nenhum código copiado). As chaves **não ficam no repositório**: como os segredos do hardware de um console, vêm de um
arquivo de texto do usuário, `keys/kirk.txt` na pasta de dados (ou `VITASHARP_KIRK_KEYS`), com linhas
`kirk1 = <32 hex>` e `kirk7.XX = <32 hex>` (semente `XX`). Sem o arquivo o motor funciona (SHA-1, aleatório, os
registradores), e um comando que precisa de uma chave ausente responde `KIRK_NOT_ENABLED` (1) com uma linha de log
dizendo qual chave. Ainda não modelados: as variantes com chave do fuse e do usuário (5/6/8/9, precisam da chave do
console derivada do fuse), o DNAS (2/3) e o grupo ECDSA (12, 13, 16-18 e a forma ECDSA do comando 1).

### O que o trace do boot ainda precisa fixar

- **O número de interrupção PSP das campainhas.** Todo `kermit*.prx` do pcff é cifrado (`~PSP`; 143 arquivos `~PSP`
  no pacote; as chaves que os abrem ficam no `pcbc` cifrado), então o lado PSP não pode ser lido antes de o núcleo
  bootá-lo. O que se sabe pelo kermit do lado PSP como o `vita_kermit` (DaveeFTW) o reconstruiu: um pedido pulsa o
  bit `4 + proc` de `0xBC300050` (proc 0 geral, 1 áudio, 2 ME) e um pedido de "trabalho" primeiro liga o bit `pin` de
  `0xBC300038` e depois pulsa o bit `pin` de `0xBC300050`; a resposta acorda um semáforo a partir de um tratador de
  interrupção. O VitaSharp mantém as campainhas no IP2 ao lado do controlador (qualquer linha pendente para o núcleo o
  segura) e `0xBC300038` como uma palavra comum do bloco do controlador até o trace dar o número.
- **Versão do chip e fuses.** Lidos pelo `pcbc`/`memlmd` (cifrados); 0 até o trace ou um dump de um console.

### O GE (motor gráfico)

Como o FW 3.74 o atende (fontes: as strings e importações do `NPXS10028/eboot.bin` e o decompilado do `SceCompat`,
só estudo; o `include/common/hardware.h` do uofw para os registradores do GE do PSP; o cabeçalho de compat da
camada de compat):

- **Ninguém no lado ARM executa listas de exibição.** O ScePspemu não tem thread de GE nem servidor de pedidos do GE:
  os servidores "Remote" dele são saída/entrada de áudio, ME (codecs, Atrac, Sas2), Msfs, Flashfs, Net, Usb, Osk,
  Peripheral, Pocs, Pspcm, entrada AVC e Dmacplus. O pcff traz o `ge.prx`/`ge_2.prx` do próprio PSP, que programam os
  registradores do GE em `0xBD400000` diretamente (não há driver kermit do GE); então as listas de exibição são
  executadas por hardware de GE no bloco de compatibilidade do SoC, como num PSP.
- **Registradores** (uofw): `0xBD400000` reset, `+0x008` o tamanho da EDRAM (em KB, 16 bits baixos), `+0x100` EXEC (o
  bit 0 roda a lista e lê 1 enquanto ela roda; bit 1 a condição de desvio; bits 8/9 a profundidade de CALL), `+0x108` o
  endereço da lista, `+0x10C` o endereço de parada (0: nenhum; o GE espera enquanto o endereço da lista for igual a
  ele), `+0x110`/`+0x114` os endereços de retorno do CALL, `+0x118`/`+0x11C` os endereços de vértices/índices,
  `+0x120`..`+0x128` a origem e as duas cópias salvas, `+0x200` o relógio de geometria, `+0x304` o estado das
  interrupções (1 SIGNAL, 2 END, 4 FINISH, 8 erro), `+0x308` as interrupções aceitas, `+0x30C`/`+0x310` ligar/confirmar,
  `+0x400` o tamanho de EDRAM em uso, `+0x800 + cmd * 4` o último valor de cada comando, `+0xC00`.. as matrizes de
  ossos, mundo, visão, projeção e texgen; o controlador da EDRAM em `0xBD500000`. O `ge.prx` espera o bit 0 do EXEC
  zerar depois de SIGNAL+END e FINISH+END e lê as duas palavras antes do endereço da lista para saber que comando o
  parou.
- **Memória em que desenha:** a VRAM do PSP (físico `0x04000000`, 2 MB), que no Vita é o topo da janela 3: janela +
  `0x3E00000` (PSP `0x8BE00000`, o `SCE_PSPEMU_VRAM` da camada de compat); o scratchpad é a janela + `0x3D00000`.
- **Para onde vai a imagem:** o driver de display do PSP aponta o controlador do LCD para um framebuffer na VRAM; o
  `SceCompatLCDDMA` (ARM `0xE5071000`, programado pelo `sceCompatStart`: 480x272, pitch de destino `0x800`, o bloco de
  framebuffer de `0x88000` bytes do `sceCompatFrameBufferInit`) o copia para o `ScePspemuFrameBuffer`, e o ScePspemu
  mostra esse bloco com `sceCompatSetDisplayConfig` / `sceDisplaySetFrameBufForCompat`. O ScePspemu usa o GXM só para
  o próprio desenho (diálogos, PocketStation, escala), não para o do PSP.

No VitaSharp o GE é nosso: `src/VitaSharp.Core/Compat/Ge` executa as listas (o bloco de registradores acima, o estado
dos comandos, a decodificação de vértices) e entrega cada lote de primitivas a um rasterizador; o de Vulkan desenha no
framebuffer do PSP na memória do PSP e escreve os pixels de volta, separado do renderizador do GXM.

### O caminho da imagem até a tela do Vita

- **Lado PSP:** o driver de display do PSP desenha (ou o GE renderiza) na VRAM e aponta o canal de scan-out em
  `0xBC800100`; o controlador de display gera o vblank (interrupção 30) a cada 16,68 ms do tempo do núcleo.
- **Lado ARM:** o `sceCompatStart` programa o `SceCompatLCDDMA` (`0xE5071000`) só com o destino (`+0x34` 480, `+0x3C`
  272, `+0x4C` o endereço do bloco do framebuffer, `+0x50` o pitch `0x800`, `+0x94` 2, `+0x98` 1, `+0xC0`
  `0x1000000`, `+4` 1 para iniciar); a suspensão termina o quadro (`+0xBC`) e o para (`+0` 1, `+8` volta a 0). A
  interrupção de quadro é a IRQ `0x4A`. O `CompatLcdDma` do VitaSharp copia a imagem do scan-out para o bloco a cada
  vblank do PSP e converte para A8B8G8R8; que a origem é o canal de scan-out é inferido (o SceCompat nunca programa a
  origem), a confirmar pelo trace do boot.
- **Na tela:** o ScePspemu mostra o bloco com `sceCompatSetDisplayConfig` (`ksceDisplaySetFrameBuf`, 480x272 pitch
  512). O `sceDisplaySetFrameBufForCompat(x, y, largura, altura, pParam, opt)` (syscall `0x45BCB941`: x, y, largura e
  um bloco {altura, pParam, opt, tamanhos}; checagens em `Display.Compat.cs`) **não é um segundo plano**: o
  display.skprx 3.74 (`FUN_810023b8`, só estudo) programa a unidade IFTU do **plano 0** do head (a mesma do
  `sceDisplaySetFrameBuf`) com o framebuffer escalado para o retângulo (x, y, largura, altura) e grava o registro do
  plano 0 do processo, o mesmo que o `ksceDisplaySetFrameBufInternal` grava (e cujo retângulo ele limpa). Então a
  última das duas chamadas é o que fica na tela, o `sceDisplayGetFrameBuf` a devolve, null deixa o plano 0 sem
  framebuffer, o resto da tela fica preto, o bit 20 das flags do SceDisplayFrameBuf é o filtro bilinear do IFTU (não
  um número de plano), e com `opt` o IFTU converte para o buffer do `opt` em vez da tela: largura x altura do opt em
  A8B8G8R8 no pitch do opt, a imagem escalada para o retângulo e todo o resto 0, com a chamada esperando a unidade
  (`IftuMemoryConversion`, na ordem da GPU). Um framebuffer null (aqui ou no `sceDisplaySetFrameBuf`) dá à unidade do
  plano uma entrada sem framebuffer: tela preta com o overlay do shell por cima; o `sceDisplaySetFrameBuf(null,
  IMMEDIATE)` é recusado (`0x80290006`) depois que o plano já teve um framebuffer (o registro guarda o pitch), e um
  sync acima de 1 sempre é. O formato `0x50000000` é A1B5G5R5 de 16 bits (formato 4 do IFTU, o par do `0x10` do A8B8G8R8). O
  `ksceDisplaySetMergeConf(head, merge, alpha)` só age no **plano 1** (unidade IFTU `2h+1`, o overlay do shell): o
  `SceIftuForDriver_AF19FD85` e o `_357EAE24` só aceitam as unidades 1 e 3, então a chamada `alpha(2h, 0)` falha
  (`0x803F0700`) e não faz nada; o boot põe merge 4 e alpha `0xFF` só no head 1. O apresentador mostra o plano 0
  posicionado (`PresentCommand.Placement`, `VulkanRenderer.CompatPlane.cs`; fora dos dumps da GPU) com o overlay do
  shell por cima, como o plano 1 é mesclado sobre o plano 0.

### Velocidade do Allegrex: o cache de blocos e o tier IL planejado

O núcleo do PSP roda a 333 MHz, então o interpretador precisa sustentar centenas de milhões de instruções por segundo
para os jogos rodarem na taxa nativa. A medida é `build/bench.sh --filter '*AllegrexBenchmarks*'`
(tests/VitaSharp.Benchmarks/AllegrexBenchmarks.cs: laços de inteiros, FPU, VFPU e chamadas/memória, o tempo por
instrução).

**Cache de blocos (feito).** O `AllegrexCore.Blocks.cs` decodifica uma vez os trechos em linha reta (até um desvio e
seu delay slot, uma instrução de sistema ou o fim da página) num vetor de registros pequenos: um código de operação
com os números de registrador e o imediato estendido já extraídos. Uma tabela de saltos executa inline as instruções
inteiras comuns (ALU, beq/bne, j/jal, jr/jalr, lw/sw); o resto passa pelo decodificador completo. As instruções inline
pulam a contabilidade de PC e Count por instrução, que é atualizada antes de qualquer outra instrução, antes de uma
exceção e no fim da execução, então tudo o que pode observá-la vê os valores do núcleo de uma instrução por vez. Um
bloco lembra o bloco em que continuou da última vez, e um desvio cujo delay slot é simples entra direto nele, sem
busca. As interrupções são conferidas entre execuções; tudo o que pode deixar uma pendente encerra a execução
(RaiseInterrupt/ClearInterrupt, instruções do COP0 e do controle de interrupção, eret, exceções, halt, Stop, uma
escrita que um dispositivo responde com interrupção), e a execução para na instrução em que o Count chega ao Compare,
então os eventos mantêm a ordem de instrução por instrução. Os blocos ficam por endereço físico em páginas de 4 KB; as
escritas do próprio núcleo descartam os blocos da página escrita, a instrução cache descarta uma página (operações hit
do I-cache) ou tudo (operações index), os controladores de DMA informam o que escrevem (`PspDmac.CodeWritten`), e
outros escritores de fora do núcleo chamam `AllegrexCore.InvalidateCode` na thread do núcleo. Isso é mais estrito que
o PSP, cujo I-cache não vê escrita nenhuma. O `sync` continua sem efeito: ele ordena acessos à memória e não mexe no
I-cache.

**FPU e VFPU no bloco (feito).** COP1, lwc1/swc1 e os opcodes 0x18/0x19 vão direto ao tratador, sem passar pelos
switches do decodificador, só com o PC de exceção gravado. add.s/sub.s/mul.s são decodificados por inteiro e tomam um
caminho curto quando os dois operandos são normais ou zero, o arredondamento é ao mais próximo e o resultado é normal
ou zero (o resultado e a causa inexact como o `Arithmetic` dá); vadd/vsub/vmul/vdot decodificam as lanes uma vez e
tomam um caminho curto enquanto os prefixos S, T e D estão em repouso. Todo o resto usa o tratador completo
(`AllegrexCore.FastPaths.cs`).

**Tier IL (feito).** O `AllegrexCore.Il.cs`, no mesmo padrão do `Backends/IlJitCompiler.cs` da CPU ARM:

1. Calor: o bloco conta as instruções a cada entrada; passado o `AllegrexCore.IlHotInstructions` (200 000 por
   padrão) a região dele é compilada uma vez, na thread do núcleo.
2. Regiões: o bloco quente e até 15 blocos decodificados que os desvios dele alcançam (destinos tomado e não tomado,
   saltos) vão para um `DynamicMethod` só. Um desvio, ou um jr, para um bloco da região é um salto dentro dele, então
   um laço fica no código compilado; cada bloco só entra quando o orçamento de instruções cabe nele inteiro.
3. Código: os registradores gerais e da FPU e o FCR31 que ele usa ficam em locais (os da FPU como float, com conversão
   de bits nas bordas), carregados na entrada e gravados de volta em toda saída; os da VFPU ficam no banco do núcleo.
   Compila as instruções
   simples da ALU, lw/sw, add.s/sub.s/mul.s inline (a operação float do host, com a causa inexact e a faixa conferidas
   ao lado; a região só entra em arredondamento ao mais próximo sem exceção da FPU habilitada), vadd/vsub/vmul numa
   operação SIMD só sobre o banco (`AllegrexCore.VfpuBank.cs`: um vetor coluna é um load de 16 bytes, qualquer outra
   ordem de lanes é reunida; uma lane com resultado NaN ou diferente de zero e no máximo FLT_MIN manda a instrução às
   regras lane a lane, e o resultado continua bit a bit o do interpretador; como o IRCompVFPU do PPSSPP transforma uma
   operação do vetor inteiro numa operação Vec4 e o backend x64 numa instrução SSE) e vdot por um `Dot4` escalar sobre
   o banco (a região só entra com os prefixos em repouso), e o desvio final:
   beq/bne/j/jal/jr/jalr e, pela codificação, blez/bgtz, bltz/bgez/bltzal/bgezal e todas as formas branch-likely (não
   tomado: o delay slot é anulado e não conta). As instruções gerais mais quentes também são compiladas direto em IL,
   como o IRCompALU/IRCompLoadStore do PPSSPP: lb/lbu/lh/lhu e sb/sh fora do delay slot, mult/multu (HI e LO no
   núcleo), mfhi/mflo/mthi/mtlo, seb/seh, ext/ins. As outras instruções que só mexem nos registradores gerais, em HI/LO e
   na memória e não desviam nem encerram o bloco (mult/div, madd/msub, mfhi/mflo, deslocamentos variáveis, rotações,
   clz/clo, min/max, add/sub/addi, traps, wsbh/bitrev, stores de byte e halfword no delay slot, loads e stores
   desalinhados, ll/sc) vão para o interpretador uma a uma de dentro do código compilado (`InterpretInline`: os locais
   gravados vão para o núcleo antes e todos os locais são recarregados depois), como o
   `Jit64::FallBackToInterpreter` do Dolphin e o fallback do IR do PPSSPP, em vez de deixar o bloco inteiro sem
   compilar; um lw/sw no delay slot vai do mesmo jeito.
4. Exatidão: um lw/sw/lh/lhu/sh desalinhado sai antes da instrução, e o interpretador gera o erro de endereço no PC exato; uma
   escrita que encerra a execução, ou uma exceção da FPU (do tratador completo para onde cai um caso fora do caminho
   rápido), sai depois dela. Uma instrução que o interpretador roda de dentro do código compilado gera as próprias
   exceções com o PC dela e, no delay slot, com Cause.BD e o PC do desvio, e o código compilado então sai.
5. Invalidação: cada bloco membro lista a cabeça da região; descartar qualquer membro descarta a região.
6. O Native AOT (Android) não tem Reflection.Emit: lá o `IlTierSupported` é falso, os blocos nunca pedem compilação e
   o cache de blocos é o caminho rápido (medido num PC com build Native AOT: cerca de 1,6 ns por instrução inteira,
   10 ns por add.s/mul.s, 19 ns por vadd.q/vmul.q antes de o vadd/vsub/vmul do cache de blocos passar ao mesmo código
   SIMD).
7. Testes: o `AllegrexIlTierTests` roda de novo todos os outros testes do Allegrex com o tier forçado e blocos de uma
   instrução, então até um teste que roda uma instrução só a roda compilada.
8. A linha `il tier:` do `compat_core.txt` da captura F8 dá a fração de instruções em código compilado, os primeiros
   bloqueadores dos blocos quentes não compilados e as instruções que o código compilado ainda entrega ao
   interpretador (contagem e os tipos mais frequentes): as próximas instruções que vale compilar. Conta também os
   vadd/vsub/vmul que a checagem SIMD mandou lane a lane e as regiões em que se entrou com um prefixo da VFPU posto (o
   interpretador roda a primeira instrução delas: compilar os prefixos é o próximo passo da VFPU quando essa contagem
   for alta).

### Boot aberto

Boot próprio do kernel do PSP para quem não tem o `pcbc.bin` (item do work plan "`pcbc` aberto", fatias a-g; o
`pcbc.bin` do usuário continua tendo preferência quando existe). No Vita, o `pcbc` decifrado é o código de "reboot" do
PSP 6.6x em `0x88600000` (Jpcsp `reboot.java`: base do reboot = início do kernel + `0x600000`): lê arquivos da tabela do
pcff pelo nome (camada de compat `payloadex`: `sceKernelBootLoadFile(BootFile{nome, buffer, tamanho})`), confere o
`pspbtcnf.bin`, carrega sysmem e loadcore e salta ao bootstart deles; o cabeçalho `~PSP` é o cabeçalho de PRX do PSP
(psdevwiki "PRX", uOFW, Jpcsp). Usados só como contrato; nada copiado.

- **Fatia a (feita): o leitor do pcff** (`Compat/Psp/PcffPackage.cs`). Depois de o SceSblFwLoader carregar o pcff, o
  InitEx lê a tabela em PSP `0x8B000000` (entradas de 12 bytes {nome, dados, tamanho}, ponteiros do PSP, terminada pelo
  primeiro nome que não aponta para dentro do pacote) e o cabeçalho de cada `~PSP` (atributo `+0x04`, tamanho
  decifrado `+0x28`, tamanho do arquivo `+0x2C`, tag `+0xD0`; o nome em `+0x0A` vem zerado no pcff). Nada é
  decifrado. Tags conhecidas (pcff do FW 3.74): `0x4C94A1F0` kernel (todo módulo do btcnf e o próprio `pspbtcnf.bin`),
  `0x457B9AF0` bibliotecas de usuário/vsh, `0x457B90F0` `hvauth_r.prx` (a única pública).
- **F8 (`compat_core.txt`)**: `pcff: N modules in M files (tamanho), tags {0x4C94A1F0 kernel xN, ...}`; uma linha
  `pcff problem: entry i "nome" <tipo>: <detalhe>` por arquivo com problema (`truncated`: nome ou dados além do pacote
  carregado; `bad-header`: `~PSP` menor que `0x150`, tamanho do arquivo diferente da tabela, tamanho decifrado 0;
  `unknown-tag`); `pcff: not read: <motivo>` sem tabela ou quando o loader falhou; e
  `boot: open stage=pcff module=<nome|-> tag=<0x...|-> result=<ok|not-loaded|no-table|truncated|bad-header|unknown-tag>`.
  O log tem a mesma etapa como `SceCompat: open boot: stage=pcff ...` e o resumo das tags.
- **Fatia c (feita): o btcnf e o modo de boot** (`Compat/Psp/PspBootConfig.cs`). `PspBootConfig.Parse` recebe o
  `/kd/pspbtcnf.bin` já decifrado (a fatia b vai alimentá-lo): cabeçalho de `0x40` bytes (assinatura `0x0F803001`,
  devkit `+0x04`, tabela de modos `+0x10`/quantidade `+0x14`, tabela de módulos `+0x20`/quantidade `+0x24`, tabela de
  nomes `+0x30`..`+0x34`), modos de `0x20` bytes {u16 entradas percorridas, u16 primeira entrada, nível de execução,
  segunda palavra} e entradas de módulo de `0x20` bytes {offset do caminho, u16 máscara de níveis em `+0x08`, modo de
  carga `+0x0A`, checagem de assinatura `+0x0B`, hash `+0x10`} (layout público: pspsdk/procfw `pspbtcnf.h`, camada de compat
  `BtcnfHeader`; bits VSH `0x01`, GAME `0x02`, UPDATER `0x04`, POPS `0x08`, APP `0x20`, UMDEMU `0x40`, MLNAPP `0x80`, as
  letras "VGUPAEM" da forma texto do btcnf). `Select(apitype)` leva o apitype que o ScePspemu grava em PSP
  `0x89FF0000` ao nível (nomes do pspsdk `pspinit.h`: `0x123`/`0x124` emulação de UMD pelo memory stick = jogo PSP /
  EBOOT.PBP → UMDEMU, `0x144` PSone do memory stick → POPS, e disco, updater, VSH e apps MLN), pega o modo cuja palavra
  de nível é esse bit (a palavra do modo conter o bit é a nossa leitura do layout público até o primeiro btcnf
  decifrado confirmar) e devolve as entradas da faixa dele com o bit, na ordem da tabela. InitEx e Start leem o
  apitype e escolhem o modo; enquanto o arquivo for `~PSP` (sem chave), a etapa diz isso.
- **F8 (`compat_core.txt`)**: `boot: open stage=btcnf module=</kd/pspbtcnf.bin|-> tag=<0x...|-> result=<ok|no-pcff|
  not-found|encrypted-no-key|bad-magic|truncated|unterminated-path|unknown-apitype|no-mode> (<detalhe>)` (ok acrescenta
  `mode= runlevel= apitype= modules=`) e, com modo, `btcnf: mode <n> (0x<apitype>): N modules [seis primeiros, +k]`. Num
  Vita hoje: `result=encrypted-no-key` com a tag `0x4C94A1F0`. O log tem as mesmas linhas como
  `SceCompat: open boot (InitEx|Start): ...`.
- **Próxima (fatia b):** decifrar `pspbtcnf.bin`, sysmem e loadcore precisa da chave da tag `0x4C94A1F0`, que só o
  `pcbc` cifrado traz; ela vem do `keys/pspemu.txt` do usuário (ver "Kernel do PSP" abaixo). Com a chave presente e a
  decifração ainda não escrita, a linha do btcnf diz `result=encrypted-key-present`.

### Kernel reimplementado

Os títulos rodam no Allegrex com um kernel nosso em C# (`src/VitaSharp.Compat.Kernel`, namespace
`VitaSharp.Core.Compat.Kernel`): nenhum código de kernel no Allegrex, nada do kernel 6.61 do firmware e nenhuma chave. É
a fonte "Reimplementação" da opção abaixo e substitui o código de boot aberto da seção anterior. Contratos do PSPSDK
aberto (cabeçalhos, códigos de erro) e do `Core/HLE` e `Core/ELF` do PPSSPP, estudados só pelo comportamento.

- **Módulos** (`CompatElfFile`, `CompatModuleLoader`): um ELF ou PRX sem cifra; o PRX vai para o menor endereço livre da
  partição do usuário (`0x08800000..0x0A000000`, os primeiros `0x4000` bytes são do usersystemlib do console) e as
  relocações (tipos 16, 32, 26, HI16, LO16) são aplicadas. `~PSP`/`~SCE` respondem `0x80020148`.
- **Arquivos de programa** (`CompatProgramFile`, `CompatPackedRelocations`): o próprio módulo ou um `EBOOT.PBP` (a parte
  `DATA.PSP`); relocações compactadas (tipo B, cabeçalho de programa `0x700000A1`). Arquivo cortado ou relocação inválida
  responde `0x8002012D` e não ocupa memória.
- **Variáveis** (`CompatVariableImport`): o endereço da variável de outro módulo entra no código e nos dados de quem a
  usa, seja qual for o primeiro a carregar. Sem quem exporte, os lugares ficam como no arquivo.
- **Módulos do título** (`ModuleLibrary`, `CompatKernel.Modules`): carregar (caminho ou buffer), iniciar, parar,
  descarregar, descarregar a si mesmo e as consultas. `module_start`/`module_stop` rodam em thread própria, criada com os
  parâmetros de thread do módulo; o resultado decide o que acontece com ele. O arquivo vem por caminho ou de um
  arquivo aberto (`sceKernelLoadModuleByID`: o resto dele). Os tamanhos de texto e dados vêm dos segmentos, não das seções.
- **Sincronização** (`CompatKernel.Synchronization`, um só jeito de esperar, vencer o tempo, cancelar e apagar para todos
  os objetos): semáforos, event flags, mutexes (a thread que termina devolve os dela), mutexes leves (estado na área de
  trabalho do título), caixas de mensagens (as mensagens ficam na memória do título), pools fixos e variáveis.
- **Imports e exports** (`CompatLinker`): por biblioteca e NID (os quatro primeiros bytes do SHA-1 do nome). Um stub de
  import vira um salto para a função que outro módulo exporta, senão `jr $ra; syscall código`, em que o código é o lugar
  da função na tabela. Uma biblioteca que chega com um módulo posterior corrige os stubs que a esperavam.
- **Chamadas de sistema**: o tratador de traps do Allegrex acha a função do código e roda o handler C# dela
  (`ThreadLibrary`, `MemoryLibrary`, `SystemLibrary`): argumentos em `$a0..$a3`, `$t0..$t3`, resultado em `$v0`. Sem
  handler: o `0x8002013A` do console, uma linha no log com o módulo, a biblioteca e o NID, e uma linha no F8.
- **Threads** (`CompatKernel.Threads`): a thread pronta de menor número de prioridade roda até esperar, terminar ou uma
  melhor ficar pronta. O tempo é o do núcleo (instruções no clock dele mais o tempo pulado com todas esperando), nunca o
  do host. Os registradores de uma thread são guardados entre duas instruções, nunca dentro de um desvio.
- **Memória**: blocos de 256 bytes na partição do usuário; as pilhas das threads, a partir do topo.
- **Callbacks** (`CompatKernel.Callbacks`): um callback notificado com a thread dele numa espera "CB" roda nessa thread
  quando nenhuma melhor quer o núcleo: o kernel põe os argumentos (notificações, o último argumento, o do próprio callback)
  no contexto dela com um endereço de retorno que é uma chamada de sistema, e a espera continua depois, no fim da fila,
  contando o que o callback fez e com o tempo dele dentro do timeout. Um callback que espera com callbacks deixa outros
  rodarem, um nível abaixo; resultado diferente de 0 apaga o callback.
- **Interrupções** (`CompatKernel.Interrupts`, `.Timers`): o kernel mantém o hardware do lado do PSP (`PspHardware`) no
  tempo dele, lê o controlador de interrupções entre duas instruções e roda os tratadores do título um depois do outro: as
  subinterrupções do vblank, os alarmes e os timers virtuais. Um tratador é um contexto próprio na pilha de interrupção (o
  topo da memória do usersystemlib) que nenhuma thread supera; uma espera nele responde `0x80020064`. Com as interrupções ou
  a troca de threads suspensas nada toma o núcleo, e uma espera responde `0x800201A7`.
- **Halt**: com todas as threads esperando, o tempo pula para o próximo evento que pode encerrar uma espera (um timeout, um
  timer, um vblank que alguém quer). Sob o `CompatCoreRunner` (`CompatKernelCore`) o núcleo para até ele. Sem evento: ocioso.
- **Tela** (`CompatKernel.Display`, `DisplayLibrary`): as esperas de vblank e o framebuffer, que vai para o canal de
  varredura do hardware no vblank; o `CompatLcdDma` o copia para o bloco do ScePspemu no vblank seguinte. Como o
  `display/setframebuf` dos pspautotests gravou: stride ou formato novo já conta como mostrado, o endereço só no vblank.
- **Controle** (`CompatKernel.Controller`, `ControllerLibrary`): `sceCtrl`. A thread principal do ScePspemu grava o controle
  depois de cada vblank do Vita com `sceCompatWriteSharedCtrl`: a metade baixa do horário da leitura do controle do Vita, os botões (os mesmos bits
  nos dois consoles) e os analógicos (x e y do esquerdo, x e y do direito, um byte cada), depois o horário de novo como
  marca. O kernel tira uma amostra por vblank, depois dos tratadores do título, ou no ciclo do título (5555 a 20000 us), e
  guarda 64. Um read dá as ainda não lidas ou espera a próxima; um peek nunca espera. Controle gravado pela metade não vale.
- **Listas do GE** (`CompatKernel.Graphics`, `GraphicsLibrary`): `sceGe_user` nos registradores do GE emulado. O GE para em
  cada SIGNAL e FINISH com a interrupção 25, que o kernel atende 10 us depois (o trabalho do GE em si não leva tempo): roda a
  função do título e então o GE segue com a lista, ou a próxima começa. Até 64 listas; esperas, endereço de stall,
  break/continue, saltos e chamadas por software, sinais de pausa e de sincronia, estado do GE na memória do título. Como
  `gpu/ge` e `gpu/signals` dos pspautotests gravaram. Restaurar o estado roda o LOADCLUT dele de novo. Uma lista com mais de 4
  milhões de comandos segue depois, passado o tempo deles (2 ciclos da CPU cada, PPSSPP), e as threads do título rodam nesse
  meio tempo; a que só volta para trás espera o título mudá-la e não custa nada. A lista parada e a chamada por software guardam as duas chamadas simples do GE (`ge.c` do uOFW). Os sinais de
  endereço de textura e CLUT (`0x20`-`0x30`, `0x38`) deixam na lista, no lugar do sinal, os comandos que definem o endereço. O título diz o kit com `sceKernelSetCompiledSdkVersion*`: os antigos
  recebem outras respostas.
- **Som** (`CompatKernel.Sound`, `AudioLibrary`): a saída do `sceAudio`. Oito canais (mono ou estéreo, um volume por lado) são
  misturados em blocos de 64 quadros a 44100 Hz; mais um canal (`Output2`, `SRC`) tem taxa própria e vai inteiro, com o volume.
  O servidor de áudio do ScePspemu toca os dois: canal 5, slot 1, comandos `0x3DF` (endereço do bloco) e `0x3E4` (endereço,
  quadros, volume com `0x8000` = 1, taxa); as interrupções virtuais 1 e 2 dele pedem o próximo, então a chamada que espera anda
  no ritmo da saída do Vita. A primeira interrupção vem na hora: o título fica um bloco ou buffer mais adiantado que num PSP.
  Sem ScePspemu o relógio é o tempo do kernel. Respostas como `audio/sceaudio`, `output2` e `blocking` dos pspautotests
  gravaram.
- **ScePspemu** (`CompatKernel.Host`): continua o do firmware. O `sceCompatInitEx` cria o kernel sobre a janela, o
  `sceCompatStart` o entrega ao `CompatCoreRunner` no lugar do núcleo puro, e o kernel faz o que o lado do Allegrex faz para
  o lado ARM: a palavra do handshake, os pedidos pela SRAM compartilhada e as campainhas das respostas (hoje arquivos
  e som; ME e energia nas fatias deles). A thread cuja chamada precisa de um pedido espera enquanto as outras rodam. Depois
  do handshake o kernel lê o programa que o ScePspemu indicou em PSP `0x89FF0008` e o inicia. Com "Kernel do PSP" em
  "Reimplementação", e no Automático sem um arquivo seu válido.
- **Arquivos** (`FileLibrary`, `CompatKernel.Files`): `IoFileMgrForUser` abre, fecha, lê, grava, posiciona, apaga, renomeia,
  diretórios, estado e diretório atual, em `ms0:`/`fatms0:`, e o `flash0:` do firmware instalado. O que o próprio kernel confere responde como o `io/file` dos
  pspautotests gravou num PSP; o resto é a resposta do ScePspemu. Os comandos estão na tabela da versão em inglês.

Fatias (40 minutos cada, todas com módulos sintéticos):

1. Feita: carga de módulo, relocação, ligação, chamadas de sistema, threads (criar, iniciar, encerrar, apagar, esperar um
   tempo, dormir, acordar, esperar o fim), blocos de memória, saída padrão, sair (`CompatKernelTests`). O título do
   ScePspemu veio com a fatia 5.
2. Feita: arquivos de programa: o contêiner `EBOOT.PBP`, relocações compactadas (tipo B), imports de variáveis, os
   parâmetros de thread do módulo, `ModuleMgrForUser` (`CompatKernelTests.Modules`).
3. Feita: semáforos, event flags, mutexes, mutexes leves, caixas de mensagens, pools e callbacks
   (`CompatKernelTests.Synchronization`, `.Pools`, `.Callbacks`). Faltam os message pipes.
4. Feita: interrupções, vblank, alarmes, timers virtuais, tempo do sistema, o halt do núcleo, o kernel sob o
   `CompatCoreRunner` (`CompatKernelTests.Interrupts`). Também feito (4b): o save state
   dele (`CompatKernelReloadTests`: todos os testes do kernel de novo, salvos e carregados num kernel novo a cada passo).
   Falta: o salvamento espera enquanto o ScePspemu tem um pedido do título; se ele não responde, é recusado com o nome do pedido.
5. Feita: ScePspemu: handshake, pedidos e respostas, o título que ele indica, arquivos (`IoFileMgrForUser`) e
   `sceKernelLoadModuleByID` (`CompatKernelTests.Files`). Também feito (5b): as chamadas assíncronas e o
   `sceIoChstat` (`CompatKernelTests.AsyncFiles`): um arquivo que as usa tem uma thread do kernel, então uma operação começa e
   termina na prioridade dessa thread, como num PSP. Também feito (5c): `sceIoDevctl`, `sceIoIoctl`, `flash0:` e os
   arquivos padrão (`CompatKernelTests.Devices`): o próprio kernel responde pelo memory stick (inserido, montado, gravável, os
   callbacks), e só o espaço livre e o filtro de nomes perguntam ao ScePspemu, que para de vez com qualquer outro comando.
   Falta (5d): mover um arquivo pelo caminho inteiro (`0x02415830`) e um diretório atual por thread; os arquivos cifrados
   (`0x0410xxxx`) vêm com a fatia 10.
6. Feita: a imagem do título na tela do Vita e o controle (`CompatKernelTests.Controller`, `PspKernelSourceTests.Screen`):
   um homebrew que desenha pela CPU mostra a imagem e recebe entrada. Falta (6b): `sceDisplayGetFramePerSec`,
   `sceDisplayIsVsync`, o tiro rápido e as chamadas de dois analógicos do `sceCtrl`.
7. Feito: listas do GE no GE emulado (`CompatKernelTests.Graphics`, `PspKernelSourceTests.ATitleDrawsWithTheGe`): um homebrew
   desenha um retângulo e um triângulo e os mostra. Feito também (7b): listas longas, sinais de endereço
   de textura e CLUT, o CLUT no estado salvo e as chamadas simples num break (`CompatKernelTests.GraphicsLists`). Falta (7c): o
   tempo do trabalho do GE (as fontes abertas só o estimam) e a profundidade da pilha de chamadas por software da lista.
8. Feito: som (`CompatKernelTests.Sound`, `PspKernelSourceTests.ATitlesToneReachesTheSoundOutput`): o tom de um homebrew chega
   à saída de som do Vita. Falta (8b): o microfone, `sceAudioOneshotOutput` e `sceVaudio`.
9. Utilitários, savedata, energia, relógio.
10. Jogos: módulos cifrados com as chaves do próprio usuário (`PspModuleDecrypter`), depois as bibliotecas que cada jogo
    pedir, pela lista do F8.

**F8 (`compat_core.txt`)**, só com este kernel em uso: `compat kernel: reimplemented (C#), state <Stopped|Running|Idle|
Exited|Failed>, modules <nome at endereço>, functions with a handler N, without N`, e uma linha por função importada que
nada atende: `compat kernel: no handler: <biblioteca> NID 0x... (module <nome>), calls N`. Depois, uma linha por módulo
(`module <nome>: file <Module|Pbp>, <estado>, tamanho, relocações, start, stop`), uma por objeto de sincronização
(`object <id> <tipo> <nome>: owner <thread|none>, waiting <threads|none>`; um `file operation` diz
`<chamada> of file N <None|Queued|Running|Done>`), uma por callback notificado que ainda não rodou
(`pending callback <id> <nome>: thread <nome>, notified N, argument 0x...`), o que cada thread esperava quando o
título ficou parado (`idle threads:`), o último arquivo recusado e o motivo (`last file refused:`) e cada variável sem quem
exporte (`no exporter: variable <biblioteca> NID 0x... (module <nome>), places N`). O ScePspemu: `ScePspemu: handshake
<Ready|Running>, title <caminho>, requests N, answers N, last error <chamada e código|none>`, uma linha por pedido sem
resposta (`pending request <chamada> <caminho>: thread <nome>, since T us of T us`) e por arquivo aberto (`open file <id>:
<caminho>, flags 0x...`) e por comando de dispositivo ou de arquivo que nada atende (`control refused: <dispositivo> 0x<comando>,
input N bytes, output N bytes: 0x<erro>`), com os caminhos do próprio título. A imagem e o controle: `framebuffer 0x..., format F, stride N,
next 0x..., format F, stride N` e `controller: <never read|buttons 0x..., sticks x,y x,y, sampled at T us of T us>` (o
último que o título leu). O som: `sound: mixer <running|stopped>, blocks N since T us of T us`, uma linha por canal em uso
(`sound channel N: <reserved|released>, <stereo|mono>, N frames, volume 0x... 0x..., left N, waiting <thread|none>`) e `sound
channel SRC: stereo, N frames at N Hz, buffers N, waiting <thread|none>`. O GE: `GE <running|stalled|stopped> at 0x..., queue <ids|none>` (`, signal 0x.. pending` ou `, end pending` enquanto o kernel não atendeu a parada) e uma linha por lista cujo id ainda
é dela (`display list <id>: <Queued|Running|Paused|Completed>, at 0x..., stall 0x..., functions <conjunto|none>`, depois
`until sceGeContinue` na lista parada e `N calls deep`). As
interrupções: `interrupts <enabled|suspended>, running <tratador|none>, pending <tratadores|none>`, `last vblank: number N, at T us of T us`, uma linha
por tratador registrado (`interrupt <n>/<sub>: handler 0x..., enabled, calls N`) e por alarme ou timer (`due T us`).

### Kernel do PSP (opção do emulador)

Uma opção do emulador (o Vita não tem), **Configurações > Avançado > Kernel do PSP**
(`--psp-kernel=auto|firmware|reimplementation`, padrão `VITASHARP_PSP_KERNEL`, senão `auto`), escolhe de onde vem o
kernel do PSP que o núcleo de compatibilidade inicia (`Compat/Psp/PspKernelSource.cs`):

| Ajuste | Usa |
|---|---|
| Automático (padrão) | o firmware do seu console quando um arquivo seu válido existe, senão a reimplementação |
| Firmware do console | só o seu arquivo; sem ele (ou com um inválido) o núcleo não é tomado, a página de configurações e o F8 dizem por quê, nada cai calado na outra fonte |
| Reimplementação | o kernel próprio do VitaSharp em C# (o kernel reimplementado acima, em construção: programas sem cifra já rodam nele, com imagem desenhada pela CPU ou pelo GE, som e controle); seus arquivos são ignorados |

Seus arquivos ficam na pasta `keys` da pasta de dados (ao lado de `fs`, a mesma pasta do `keys/kirk.txt`; no Windows
`%APPDATA%\VitaSharp\keys`). O VitaSharp não distribui nenhum deles e nunca os grava numa captura:

- `keys/pcbc.bin`: o código de boot decifrado (PSP `0x88600000`, os `0x5CE0` bytes que o SceCompat carrega na janela
  + `0x600000`). O `os0:kd/pcbc.bin` (onde as versões anteriores o liam) continua valendo, depois do `keys/pcbc.bin`.
  Conferido antes de usar: não vazio, no máximo `0xA00000` bytes, palavras de 32 bits inteiras, não é um contêiner
  SELF/ELF/`~PSP`, não é texto cifrado (mais de 7,5 bits por byte: a camada interna do skprx, não o dump).
- `keys/pspemu.txt`: a chave da tag `0x4C94A1F0` (os módulos de kernel do PSP no pcff), uma linha
  `tag.4C94A1F0 = <32 ou 288 dígitos hex>`; `#` começa um comentário.

**Como tirá-los do seu próprio Vita.** Os dois vêm só do console que você tem; o VitaSharp não procura, não deriva e
não distribui chave nenhuma. Num Vita com o ambiente homebrew, use uma ferramenta pública de dump de memória do
kernel da cena (qualquer plugin ou homebrew que copie memória do kernel para o cartão de memória) para copiar, depois
que o emulador de PSP iniciou um título de PSP (depois do `sceCompatInitEx`), os `0x5CE0` bytes da janela do emulador
de PSP + `0x600000` (a janela do SceCompat, PSP `0x88600000`) para `pcbc.bin`. Passe o arquivo para o PC pelo modo
USB ou FTP do gerenciador de arquivos e coloque-o em `keys/`. Uma chave que você tirou dessa imagem do seu próprio console vai no
`keys/pspemu.txt` como acima.

**F8 (`compat_core.txt`) e log:** `psp kernel: source=<firmware|reimplementation|none>
(setting=<auto|firmware|reimplementation>) reason=<...>`; o motivo cita o arquivo (`keys/pcbc.bin`,
`os0:kd/pcbc.bin`, `keys/pspemu.txt`, nunca um caminho do PC) com o tamanho e os 4 primeiros bytes do SHA-256, ou o
que falta ou está inválido (`missing`, `empty`, `too-large`, `not-word-aligned`, `container`, `encrypted`,
`no-tag-key`, `bad-key`). Antes do InitEx: `source=none ... reason=InitEx has not run`. O log tem a mesma linha como
`SceCompat: psp kernel: ...` (um erro quando o firmware é pedido e falta). A linha seguinte diz até onde o boot chegou,
e sai também no log depois de cada passo: `psp boot: kernel <fonte>, InitEx <ok|0xNNNNNNNN|not called>, Start <...>,
handshake <...>` (`Start 0x8001000D`: a licença do título não passou).

### O que exige chaves e o que não exige

| Item | Quem decifra num Vita | VitaSharp |
|---|---|---|
| Camada SELF do `pcff.skprx` | o processador seguro (SceSblFwLoader) | a decifração de SELF que já existe (`self2elf`) já dá o pacote em claro (nomes e ponteiros do PSP legíveis): nenhuma chave nova |
| Camada interna do `pcbc.skprx` | o processador seguro (SceSblFwLoader / `compat_sm`) | depois do `self2elf` os `0x5CE0` bytes continuam cifrados (7,99 bits/byte). Chaves que o projeto não tem e não vai procurar nem derivar (decisão do lead, 11/11/2026). Único caminho: um `pcbc.bin` tirado pelo usuário do próprio console (CDRAM + `0x600000` depois do InitEx), nunca no repositório |
| Comandos `0x10006`/`0x30006` do `compat_sm` | o processador seguro | nada a decifrar: emulados como status 0 |
| Módulos `~PSP` dentro do flash0 e EBOOT/PRX dos jogos | o kernel do PSP (memlmd) pelo KIRK | o KIRK é emulado como hardware de compatibilidade (`PspKirk`); as chaves vêm do `keys/kirk.txt` do usuário, nunca do repositório (veja "KIRK"; nenhuma chave está escrita nesta nota) |
| `661.PBP` (camada de compat) | o lado PSP (PSAR pelo KIRK) | vem com o KIRK |
| rif / act.dat / NPDRM | NpDrm do Vita (HLE) + npdrm do PSP (KIRK) | HLE existente do lado Vita; lado PSP vem com o KIRK |

## 3. Referências

| Referência | O que estudar | Licença | Reuso |
|---|---|---|---|
| PPSSPP | interpretador e IR JIT do Allegrex, VFPU (prefixos, tabelas de matemática exata), GE (listas de exibição, decodificador de vértices, backend Vulkan), KIRK (`ext/libkirk`) | GPL-2.0 ou posterior | compatível com a GPL-3 do VitaSharp; pela regra do projeto estudamos e escrevemos nosso C#; tabelas de opcodes e constantes da VFPU podem ser portadas com atribuição se o lead decidir |
| Jpcsp | o único LLE aberto do hardware do PSP: boot pre-IPL/IPL, módulos reais do kernel, controlador de interrupções, timers, DMAC, KIRK como hardware | GPL-3.0 | como acima; a melhor referência para a fase 3 |
| camada de compat de PSP (de terceiros, GPL-3) | layout dos pedidos/interrupções kermit, pacote do flash0, layout da janela/Grab, internos do ScePspemu | GPL-3.0 | estudo; roda sem mudança no VitaSharp como código de terceiro |
| VitaMips (Hykem) | código de boot próprio em `0x88600000` iniciado com `sceCompatStart`, KIRK emulado em software | a conferir | desenho do código de boot sintético dos testes |
| psdevwiki (páginas SceCompat, compat_sm, Kermit, ScePspemu) e vita-headers | nomes dos comandos seguros, Grab, mailbox | wiki / MIT | só fatos |
| pspautotests | testes de comportamento de CPU/VFPU/GE | a conferir | ideias para os nossos testes sintéticos (nenhum binário de PSP na suíte) |

## 4. Plano

Fases (tamanhos como no work plan: `[M]` horas, `[G]` um dia ou mais):

1. **Primeira entrega mínima testável [G, ~2-3 dias].** Um interpretador inteiro do Allegrex (sem FPU/VFPU) numa
   thread de guest própria; a visão de endereços do PSP sobre a janela do SceCompat (as quatro janelas do Grab, o
   buraco); a SRAM compartilhada, as campainhas da mailbox e o caminho das IRQ `0x44`-`0x4A` no SceCompat, escritos
   como o módulo faz; `sceCompatInitEx` carrega o código de boot pelo HLE do SceSblFwLoader (um fixture nos testes);
   `sceCompatStart` o executa. Teste: um código de boot MIPS sintético montado no teste (bytes nossos, sem firmware)
   que põe 1 na palavra do aperto de mão, espera 2, escreve 3, posta um pedido no canal 3, espera a resposta e trata
   uma interrupção virtual. Confere: `sceCompatWaitSpecialRequest(1)` = 0, `sceCompatWaitAndGetRequest(3, 0)` devolve
   o pedido, o núcleo vê o valor de `sceCompatReturnValueEx` e as palavras de `sceCompatWriteSharedCtrl`,
   `sceCompatInterrupt(9)` chega ao tratador, `sceCompatStop` para. Falha hoje (o InitEx responde `0x80027205`).
2. **Allegrex completo [G, 1-2 semanas].** FPU, VFPU, exceções/interrupções do COP0, instruções de cache, contagem de
   ciclos para o clock do núcleo; testes de ISA por grupo de instruções, VFPU conferida contra valores calculados à mão
   pela semântica documentada.
3. **Hardware do lado PSP [G, 2-4 semanas, o GE domina].** Boot do `pcbc` (o `pcbc.bin` do usuário) + `pcff` com log
   de "MMIO desconhecido"; implementar o que ele toca: controlador de interrupções, timer, DMAC, DMA do LCD para o
   framebuffer do ScePspemu, KIRK (depois da decisão do lead sobre as chaves), GE em Vulkan. Meta: o núcleo chega ao
   estado 1 do aperto de mão e o ScePspemu de verdade atende os primeiros pedidos msfs/flashfs.
4. **ScePspemu de ponta a ponta [G, ~1 semana].** Seguir os logs: as lacunas de HLE que o ScePspemu encontra (áudio,
   codecs do ME, msfs, energia, tela), um homebrew de PSP, depois um jogo de PSP e um de PSone; suspensão/retomada
   (`0x10006` com token, estados 2/3) e save states do núcleo.
5. **camada de compat 6.61 [M-G].** Os hooks da própria camada de compat e o flash0 dele (nenhum código para a camada de compat no
   VitaSharp); o patch dele no `sceCompatSecSetSSRAMAcl` tem de achar o `pcbc` decifrado em `0x88602D70`.
6. **Desempenho [G].** JIT do Allegrex (IR JIT do PPSSPP, Dolphin e o JIT ARM existente como referências), lotes do
   GE; medido em gameplay.

Riscos e bloqueios:

- **Cifra interna do `pcbc`** bloqueia da fase 3 em diante com o código de boot real até o usuário fornecer o
  `pcbc.bin`. As fases 1-2 não precisam dele.
- **Chaves do KIRK:** sem o `keys/kirk.txt` do usuário nenhum módulo `~PSP` carrega (fase 3).
- **Hardware do GE** no Vita não é documentado; o GE do PSP (PPSSPP/Jpcsp) é o modelo, com o risco de o hardware de
  compatibilidade ser diferente.
- **Registradores de compatibilidade desconhecidos** (Grab, bancos da mailbox, bits do DMA do LCD): inferidos só do
  SceCompat; o trace do boot os fixa.
- **Custo:** emulação dentro de emulação; o interpretador vai ser lento até a fase 6.
