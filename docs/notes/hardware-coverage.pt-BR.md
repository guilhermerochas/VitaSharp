<!-- pair: hardware-coverage.md sha256=b16a00d734d36c08d83929777fc5e327cdfaff07b4dc6aa628fb7584093cded5 -->
# Cobertura do hardware (SoC e console do PS Vita)

*English: [hardware-coverage.md](hardware-coverage.md).*

Inventário dos blocos de hardware do PS Vita (o SoC CXD5315GG do PCH-1000, os chips em volta e a variante PS TV).
Para cada bloco: o que o driver do FW 3.74 espera do hardware, como o VitaSharp atende hoje e o que falta. É uma nota
de estudo, sem código de produto. Fontes: os módulos do FW 3.74 decifrados e descompilados com as ferramentas de RE
locais (`%LOCALAPPDATA%\VitaSharpTools\fw374`, só estudo, nada copiado), o HLE em `src/VitaSharp.Core` (o comentário
de cabeçalho de cada arquivo de driver, que registra o que o módulo faz), o plano de trabalho, `docs/notes/psp-compat.md`,
`docs/notes/online-features.md`, `docs/hle/F-devices-media.md` e estas páginas públicas: psdevwiki
([Hardware](https://psdevwiki.com/vita/Hardware), [Pinout](https://psdevwiki.com/vita/Pinout); o site recusa acesso
automático, então os pontos marcados "a confirmar" pedem leitura à mão), o
[PlayStation Vita architecture](https://www.copetti.org/writings/consoles/playstation-vita) de Rodrigo Copetti, a
página do [VVNZRunner](https://gamebrew.org/wiki/VVNZRunner_Vita) e o README do
[VitaLoader Redux](https://github.com/CreepNT/VitaLoaderRedux).

## Como o VitaSharp atende o hardware

Os drivers de kernel do firmware falam com registradores, barramentos e coprocessadores. O VitaSharp não tem SoC por
trás deles. Um driver é atendido de um de três jeitos:

- **HLE do driver:** as entradas `[Hle]` fazem o que o módulo faz, sobre estado emulado (a maior parte do `os0:kd` e
  da boot image). Onde existe um dispositivo, o estado vem de um dispositivo do host (áudio, webcam, controle,
  sockets).
- **Default documentado (`[Hle(Default = true)]`):** as checagens do próprio módulo e depois a resposta que o módulo
  dá sem o dispositivo (sem cabo, sem cartão, sem aparelho pareado, sem processador seguro). O `hle-coverage` conta
  esses à parte.
- **Emulação num nível acima:** o trabalho do hardware é feito uma camada acima (a GPU no nível dos comandos GXM, o
  codec engine no nível das bibliotecas de decodificação, o armazenamento no nível de arquivos).

O que separa o núcleo de compatibilidade (Allegrex) do resto: é um **coprocessador que roda o próprio código**, e
nenhuma camada acima pode substituí-lo, porque o código que roda nele (o kernel do PSP e os jogos de PSP) é o próprio
conteúdo. O levantamento abaixo procurou outros blocos desse tipo. Os coprocessadores do Vita que rodam firmware
próprio são: o Allegrex (`pcbc`/`pcff`), o Venezia (`os0:kd/vnzimg.skprx`), as unidades VIP
(`os0:kd/vipimg.skprx`), o processador seguro (`os0:sm/*.self`), o chip de Wi-Fi/Bluetooth
(`os0:kd/wlanbt_robin_img_ax.skprx`), o syscon e o sensor de movimento (o firmware desses dois está no pacote de
atualização, não é rodado pelo lado ARM). Só o Allegrex e o Venezia rodam código que não vem do firmware da Sony:
títulos de PSP no primeiro, código MeP de homebrew (VVNZRunner) no segundo.

## Resumo

Classes: **(a)** hardware ausente que bloqueia funcionalidade real; **(b)** parcial; **(c)** fora de escopo (limite
registrado, não é para emular); **ok** coberto.

| Bloco | Driver do FW 3.74 | VitaSharp hoje | Classe |
|---|---|---|---|
| ARM Cortex-A9 MPCore (4 núcleos, VFPv3, NEON) | o próprio kernel | LLE: interpretador, JIT IL e nativo para A32/T16/T32/VFP/NEON (`Cpu/`), modos de exceção | ok |
| GPU SGX543MP4+ | `gpu_es4.skprx`, `SceGpuEs4`, `libgpu_es4`/`libgxm_es4` | fluxos de comandos GXM desenhados em Vulkan (`Gpu/`, `Gxm/`); serviços do `SceGpuEs4ForDriver` como registros, nunca trava | ok (nível alto) |
| Processador seguro (Toshiba MeP, "F00D") | `os0:sm/*.self`, `sm_comm`, `ss_mgr`, `SceSblFwLoader` | decifração de SELF/PFS pelo código do próprio emulador; comandos seguros recusam (`0x80020004`) ou respondem status 0 onde não devolvem dados | (c) |
| Núcleo de compatibilidade PSP (Allegrex) | `SceCompat`, `os0:kd/pcbc.skprx`, `vs0:app/NPXS10028/pcff.skprx` | o ScePspemu real roda até o `sceCompatInitEx`, que recusa: sem núcleo | **(a)** (item do plano de trabalho já existe) |
| Processador de mídia Venezia (núcleos MeP + IVC2) | o `SceCodecEngineWrapper` carrega o `vnzimg.skprx`; `SceAvcodec`, `SceAudioin`, `SceNgs` o usam | não emulado; as bibliotecas de decodificação são HLE no nível de usuário (ATRAC9 próprio, FFmpeg para AVC/MP3/AAC/MPEG-4/G.729); a contabilidade do wrapper é HLE, os RPCs respondem 0 | **(a)** para código MeP, **(b)** para codecs |
| Unidades de imagem VIP | `SceCodecEngineWrapper` ("SceVipDriverPu0/1") carrega o `vipimg.skprx` | não emulado; o trabalho de câmera e JPEG é feito pelas bibliotecas em HLE | ok (nível alto); a confirmar o que elas atendem |
| Controladores de DMA, DMA de cripto DMAC5 | `dmacmgr.skprx`, `ss_mgr` (DMAC5) | cópias em HLE; AES/DES/HMAC do DMAC5 com chave em memória implementados; slots de chave preenchidos pelo processador seguro recusam | ok; slots de chave (c) |
| Tela: planos IFTU, cabeças DSI, painel OLED / LCD | `display.skprx`, `lowio` (IFTU, DSI), `oled.skprx`, `lcd.skprx` | o HLE do SceDisplay compõe os planos; cabeça 0 = painel OLED (DDB id 0); o LCD responde "sem painel" (PCH-1000) | ok (PCH-1000) |
| Transmissor HDMI + CEC (PS TV) | `hdmi.skprx`, cabeça DSI 1, HDMI do `SceAVConfig` | portátil: "sem transmissor, sem monitor", chamadas HDMI do AVConfig `0x803A0109` depois da checagem de NULL; modelo PS TV: um monitor que aceita todo modo de vídeo/áudio da tabela, resolução, faixa RGB, escala da saída (planos da cabeça 1), volume master, escurecimento automático; a informação do monitor (`sceAVConfigHdmiGetMonitorInfo`) e a resolução automática escolhida pelos bits de modo do monitor (720p, senão 480p), como no 3.74; o CEC liga, desliga e enfileira o one-touch play, sem aparelho no barramento | ok; uma TV de verdade no barramento CEC (c) |
| Câmeras (frontal/traseira), MIPI CSI-2, ISP | `SceCamera`, `lowio` (CSI) | webcam do host / imagem fixa / cinza por câmera (`Host/Camera.cs`, `CameraSetup.cs`); registradores do sensor guardados; modelo PS TV: sem câmeras (`0x802E0010`, como o `SceCameraDummy`) | ok |
| Tela de toque frontal, touchpad traseiro | `SceTouch` | mouse/toque do host nos dois painéis | ok |
| Movimento: acelerômetro, giroscópio | `SceMotionDev`, `SceMotion` | giroscópio/acelerômetro do host (controle SDL, sensores do celular); modelo PS TV: sem sensor (todo valor 0, como o `SceMotionDevDummy`) | ok |
| Movimento: magnetômetro | `SceMotionDev`, `SceMotion` | campo do host (magnetômetro do celular no Android, `heading@` roteirizado no PC): matriz NED e campo estável com o magnetômetro ligado | feito (era **(b)**); a calibração gravada como o 3.74; falta o anel de registros brutos |
| GPS / localização | `SceGps` (driver do modem), `liblocation`, `location_provider` | desligada por padrão ("aplicativo sem permissão"); posição fixa (PC) ou a do celular (Android) quando a opção dá uma | **(b)** |
| Modem 3G (PCH-1100) | `SceBbmc`, modem USB | ausente, como no modelo Wi-Fi que a unidade é (`0x80330003`) | (c) (fiel ao modelo; o serviço 3G acabou) |
| Wi-Fi infraestrutura | `SceWlanBt`, `SceNetPs`, `wlanbt_robin_img_ax.skprx` | sockets do host (`--net=real`); perfil offline senão | ok |
| Wi-Fi ad hoc | ad hoc do `SceNetPs`, `pspnet_adhoc`, `sceNetAdhocctl*`, Matching | desligado por padrão; com `--adhoc-lan=on` grupos ad hoc do PSP e PDP entre instâncias na rede local | **(b)**, 1ª parte feita |
| Bluetooth | `SceBt`, `SceHid` | teclado e mouse: os do host, como dispositivos pareados (`--bt-keyboard-mouse=on`); sem fone, sem controles (`NoHardware.KernelServices.cs`) | **(b)** (fone; controles no item PS TV); teclado/mouse feitos |
| Porta USB de dispositivo (conector multiuso) | `SceUdcd`, `usbstor*`, `SceUsbMtp`, `usbpspcm`, `usbdev_serial` | cabo desconectado (`0x10`); `VITASHARP_USB_HOST=mtp`: um PC emulado abre uma sessão MTP | **(b)** (Content Manager, armazenamento USB) |
| Portas USB de host (PS TV) | `SceUsbd`, `SceUsbMass`, `SceUsbAudio`, `SceUsbEtherRtl/Smsc`, `SceUsbServ` | nada conectado por padrão; a porta aceita um microfone USB (`SceUsbAudioIn`, `Host/UsbHostPort.cs`), só por teste: o microfone do host não é oferecido ali. No sistema normal o 3.74 também aceita DualShock 3/4 por cabo (aqui, portas 1-4) e adaptadores Ethernet; armazenamento USB é só do modo de segurança (`SceUsbMass`) e nenhum driver aceita teclado USB | ok; a rede responde como um PS TV no Wi-Fi (seção abaixo) |
| Slot do cartucho | `sdif` host 1, `gcauthmgr` | dump do cartucho servido por arquivos (`gro0:`/`grw0:`); a autenticação recusa | ok; autenticação (c) |
| Cartão de memória, eMMC interno | `msif.skprx`, `sdif` host 0, `sdstor.skprx` | partições servidas por arquivos; acesso a setores com log por chamador; arquivos de imagem podem servir o eMMC e o cartão de memória (setores e partições do `sdstor0:`); sem eles o acesso cru falha (`0x803D0000`, `0x8032001A`) | **(b)** |
| Syscon, energia, bateria, RTC, botões | `syscon.skprx`, `ScePower`, `rtc.skprx` | HLE com bateria, carregador, eventos, timers de ociosidade, botão de energia, alarmes | ok |
| Saída de áudio, chip de codec, conector de fone | `SceAudio`, `SceCodec` (I2C 0x34), `SceHpremote` | dispositivo de áudio do host; ajustes do codec aceitos; nada no conector | ok |
| Microfone | `SceAudioin`, `SceCodec` | captura do host (OpenAL Soft no desktop, `AudioRecord` no Android) reamostrada para a taxa da porta no ritmo de grain do guest; silêncio sem dispositivo | feito (era **(b)**) |
| Controles além do embutido, vibração, light bar | `SceCtrl`, `SceDs3`, `SceHid`, `SceBt` | só a porta 0 (o controle embutido); `sceCtrlSetActuator`/`SetLightBar` ignorados (0; o console responde `0x80340021` à light bar); modelo PS TV: as portas 1-4 são os controles do host, com vibração e a cor da light bar (`Host/ControllerLightBars.cs`, nos controles cuja luz o SDL muda); `sceCtrlIsMultiControllerSupported` = 0 | **(b)**, parte do modelo PS TV |
| Interrupções, timers, GPIO, I2C, gerador de clock, registradores pervasive | `intrmgr`, `systimer`, `lowio`, `SceClockgen` | modelos em HLE; os timers do sistema geram interrupções em tempo de guest; GPIO/I2C sem dispositivos atrás | ok |
| Modelo do console (PCH-1000 / PCH-1100 / PCH-2000 / VTE-1000 PS TV) | SceSblAIMgr, hardware info do syscon, `vs0` por modelo | PCH-1000 CEX ou o modelo PS TV (`ConsoleModel`; sub code 0x201, placa 0x70 no hardware info); a linha `model:` da captura F8 | ok; PCH-1100 e PCH-2000 não são modelos aqui (seção abaixo) |

## Recursos do aparelho e do software do sistema (levantamento de 2026-12-03)

A tabela acima é o hardware. Esta é o que a pessoa faz com o console (a diretriz do work plan "emular tudo o que for
possível do Vita", 10/11/2026): os núcleos de compatibilidade, os apps do sistema e os grupos do VitaSDK que o plano
tinha marcado "não se aplica" (Mono do PSM, Piglet, ShaccCg: não são ignorados, os três rodam). Fontes: esta nota,
`system-apps.md`, `online-features.md`, o plano de trabalho e o código onde a nota era antiga (a linha de Bluetooth acima estava
velha: teclado e mouse estão feitos). 23 recursos: **9 funcionam**, **4 já tinham item no plano de trabalho**, **10
não tinham e ganharam item próprio** na seção "Firmware e sistema" do plano de trabalho, logo depois de "Emular tudo o que for
possível do Vita". "Funciona" quer dizer que o app ou a biblioteca do próprio firmware roda e mostra o que deve; o
que precisa de servidor de verdade ou de um segundo aparelho está dito na coluna da prova. Os 4 blocos de hardware com
item (ad hoc, Venezia, codecs CELP, porta USB de dispositivo) ficam na tabela de hardware acima.

| Recurso | Estado | Prova |
|---|---|---|
| Títulos de PSP e PSone (núcleo Allegrex) | já tem item | work plan "Núcleo de compatibilidade PSP" (P0), "Kernel do PSP", "Jogos de PSP pelo emulador de PSP do próprio Vita"; `psp-compat.md` |
| Runtime e instalador do PlayStation Mobile | já tem item | work plan "PlayStation Mobile" (P1): roda dois apps PSM de terceiros até a fase; licença e o resto seguem abertos ali; `docs/hle/H-psm.md` |
| Mono do PSM (`libmono`, `libmono_bridge`) | já funciona | LLE dos módulos do próprio runtime; o GravityNinja entra na fase depois da correção do `generic_info` (work plan, item do PSM e "Corrigido"); `PsmHleTests` |
| Piglet (GLES2 + EGL sobre o GXM) | já funciona | HLE `Hle/Modules/Piglet*.cs`; testes `PigletHleTests`, `PigletHotPathAllocationTests` |
| ShaccCg (`libshacccg`, o compilador de shaders) | já funciona | não é do firmware: o módulo da Sony roda sem mudança (LLE); `docs/hle/user-exports.md` (as 11 `sceShaccCg*` rodam do módulo), testes do compilador do Piglet em `docs/development.md` |
| Remote Play do PS4 (NPXS10013 "PS4 Link") | item novo | abre a escolha (Remote Play / Second Screen); a `libSceTeleportClient` é só HLE de argumentos (`SystemFallback.TeleportSulphaPromoter.cs`) |
| Remote Play do PS3 (NPXS10012) | item novo | abre e desenha o guia de registro e o campo do número (`system-apps.md`); sem conexão |
| Modelo PS TV (VTE-1000) | já tem item | work plan "Modelo PS TV (VTE-1000), o que falta"; seção acima |
| Near (NPXS10000, `libSceNearUtil`) | item novo | o app abre até as páginas de introdução (fix/system-apps-7); os jogos veem um console sem o servidor Near (`Hle/Modules/Near.Client.cs`, `NearHleTests`): inicializa, ninguém por perto; com o NearUtilService do NPXS10032 já de pé respondem o cliente do firmware (sysmodule 0x2B) e esse serviço (`NearServiceTests`) |
| Party (NPXS10001, `SceNpParty`, voz) | item novo | o app abre até "Sign up for PSN"; `sceNpPartyGetState` = sem party (`docs/hle/E2-np.md`) |
| Content Manager: lado do cartão de memória (NPXS10026) | já funciona | menu e "Manage Content on Memory Card" rodam do app do firmware (`system-apps.md`; work plan "Validar a fundo TODOS os apps do sistema", [x]) |
| Content Manager por USB (PC, PS3) | já tem item | work plan "Porta USB de dispositivo conectada a um host emulado" |
| Content Manager por Wi-Fi (PC) | em andamento | a busca, o pareamento e a conexão são do `libmtp` do firmware; com `--net=real` ele agora recebe o que pede ao console (a palavra de estado do Wi-Fi, `wlan0` e o endereço dela) e os sockets dele alcançam um PC roteirizado em 127.0.0.1 (`ContentManagerWifiTests`); ainda não confirmado com o app do firmware e um PC de verdade. Os sockets dele não abrem nem enviam nada sem um aplicativo do sistema na tela; com `--net-allow=`, liste o PC pelo endereço IP. A conta PSN que o app pede em seguida existe com `--psn=on`. A captura F8 diz o estado do Wi-Fi, se há conta, e a última operação e o último evento. Falta: confirmar listar e copiar com o `libmtp` do firmware (por enquanto o PC roteirizado copia uma foto, uma música e um vídeo nos dois sentidos contra o lado do console feito pelo próprio teste). No Linux, a porta 999 precisa de `net.ipv4.ip_unprivileged_port_start` |
| Câmera: frontal/traseira, foto e vídeo (app Fotos) | já funciona | webcam do host; foto salva em `ux0:picture/CAMERA` e vídeo MP4 gravado, os dois abrem em Fotos (work plan, entrada da câmera em "Corrigido"); `CameraUdcdHleTests` |
| Cartas AR (ambiente AR virtual) | já funciona | PC pronto (`docs/ar-cards.md`, work plan "Cartas VR/AR no PC", aguardando o teste do usuário); a parte do Android tem o item "Cartas VR/AR no Android" |
| App Vídeos (NPXS10010) | item novo | desenha o menu (`system-apps.md`); nenhuma varredura nem teste toca um arquivo |
| App Música (NPXS10009) | item novo | menu e biblioteca vazia funcionam; arquivos copiados à mão não aparecem; sem prova de reprodução (`system-apps.md`) |
| Navegador (NPXS10003, processo WebKit NPXS10083) | já funciona | inicia o próprio processo do motor web, favoritos e o erro "Cannot display the page" sem rede (fix/system-apps-7); HTTPS com rede está em "Corrigido, falta testar" (`sslca1`) |
| PlayStation Store (NPXS10002, `SceNpCommerce2`) | item novo | o app abre até NW-2288-0 (sem rede); a Commerce2 dos jogos falha como servidor fora do ar (`online-features.md`) |
| Amigos (NPXS10006, amigos do `sceNpBasic`) | item novo | o app abre até "You must sign in"; nos jogos a lista de amigos é só o usuário (`online-features.md`) |
| Mensagens (NPXS10014, `SceNpMessage`) | item novo | o app abre até "Sign up for PSN"; as mensagens dos jogos falham como servidor fora do ar (`online-features.md`) |
| Email (NPXS10072) | já funciona | cria o banco e mostra Email Accounts / Add Email Account (fix/system-apps-3); conta real pela rede não conferida |
| Calendário (NPXS10091, NPXS10092) | já funciona | abre, mostra NW-2288-0 sem rede, sem cair na tela de bloqueio (fix/system-apps-6); com rede não conferido |

Não conferido neste levantamento (nenhum jogo, emulador ou rede foi rodado): o comportamento dos apps veio das notas e
do plano de trabalho, não foi rodado de novo; a reprodução de Vídeos e Música, Email e Calendário com rede de verdade, a
página HTTPS do Navegador e os nomes dos módulos por trás do Remote Play do PS3 (os imports não foram listados) são as
perguntas abertas de onde os itens novos partem.

## As lacunas em detalhe

### (a) Núcleo de compatibilidade Allegrex

Estudo, plano e fases em [psp-compat.pt-BR.md](psp-compat.pt-BR.md) e no item do work plan "Núcleo de
compatibilidade PSP". Impacto: todo título de PSP e PSone, homebrew de PSP, camada de compat do PSP. A maior peça é o GE do PSP.

### (a)/(b) Processador de mídia Venezia

- **O que o firmware faz:** o `SceCodecEngineWrapper` (boot image) monta as janelas de memória do engine, pede ao
  `SceSblFwLoader` que carregue nelas o `os0:kd/vnzimg.skprx` ("SceVeneziaImage"), liga os núcleos pelos
  registradores pervasive e espera o engine informar o estado 8. Os decodificadores (`SceAvcodec`: AVC, MPEG-4, MP3,
  AAC, ATRAC9, CELP, JPEG), o caminho do microfone (`SceAudioin`) e o `SceNgs` mandam RPCs ao firmware dele. O mesmo
  módulo carrega o `os0:kd/vipimg.skprx` nas duas unidades VIP ("SceVipDriverPu0/1"; a confirmar o que atendem).
- **Hoje:** a opção de modelo (`--model=pstv`, `VITASHARP_MODEL`, Configurações > Emulação > Modelo; `ConsoleModel`)
  faz o aparelho ser um PS TV: bit 0x200 do sub code (IsDolce / IsGenuineDolce = 1), `sceCtrlIsMultiControllerSupported`
  = 1, portas 1-4 = os controles do host um a um, `sceCtrlSetActuator` nos motores do controle (rumble do SDL). Falta:
  o `vs0` do PS TV, os dispositivos do PS TV (câmera/toque/movimento "dummy"), HDMI, USB host, barra de luz, o tipo de
  placa na informação de hardware, os controles no Android.
- **Parte (a):** código que manda os próprios programas MeP ao Venezia não tem onde rodar. O plugin de kernel
  homebrew VVNZRunner faz exatamente isso (uma API para rodar código Toshiba MeP em até 6 núcleos, 7 no modo
  estendido do `sceCodecEngineChangeNumWorkerCoresMax`), e o homebrew feito sobre ele não recebe resultado. Pela
  regra do projeto o plugin roda sem mudança (LLE), então o único caminho é emular o engine. Ao contrário do `pcbc`,
  o `vnzimg.skprx` sai do `self2elf` em claro (entropia medida 4,4-5,5 bits/byte, strings legíveis): nenhuma chave
  bloqueia. O coprocessador IVC2 (a unidade vetorial de cada núcleo) não tem documentação pública; o VitaLoader Redux
  o lista como não implementado.
- **Parte (b) (codecs):** o HLE não tem decodificador CELP (criar um responde o erro de tipo inválido, com aviso), e
  os codificadores CELP e G.729 produzem quadros zerados; o decodificador JPEG dividido é recusado. Usuários: chat de
  voz (`SceVoice`, Party), gravação de voz, jogos que gravam e tocam o microfone.
- **Tamanho:** interpretador do núcleo MeP [G]; IVC2 [G, ISA desconhecida]; rodar o `vnzimg` até o estado 8 e atender
  os RPCs [G]. Decodificador CELP pela ISO/IEC 14496-3 [G].
- **Primeira entrega testável:** interpretador do núcleo MeP-c5 (a ISA base está nos manuais MeP da Toshiba) numa
  thread de guest, com um programa sintético montado no teste (bytes nossos: aritmética, loads/stores, desvios, uma
  escrita de mailbox que o lado ARM lê). Para o CELP: a tabela de tamanho de quadro por modo de taxa conferida com o
  contrato do `SceAudiodec`, depois quadros decodificados comparados com valores calculados pela norma.

### (b) Modelo PS TV (controles, vibração, HDMI, USB host, Ethernet)

- **O que o firmware faz:** um PS TV (VTE-1000, "dolce") é reconhecido pela identidade do KBL (bit `0x200` do product
  sub code, tipo de placa `0x51`/`0x70`/`0x72` no hardware info), que o `ksceSblAimgrIsDolce` e os patches de `vs0`
  por modelo (target 2 do pacote de firmware) seguem. Nele o `SceDs3` e o `SceBt`/`SceHid`/`SceUsbd` atendem até
  quatro controles DS3/DS4 (portas 1-4, vibração pelo `sceCtrlSetActuator`, light bar), o transmissor HDMI e o CEC
  funcionam, o `SceCameraDummy`, o `SceTouchDummy` e o `SceMotionDevDummy` substituem os dispositivos do portátil, e
  as portas USB de host e o adaptador Ethernet USB funcionam.
- **Hoje:** a opção de modelo (`ConsoleModel`) faz do aparelho um PS TV: sub code 0x201, placa 0x70 no hardware info
  (KBL, `ksceSysconGetHardwareInfo`, a ponte), portas 1-4 e vibração nos controles do host, e o HDMI como um monitor
  que aceita todo modo da tabela (`ksceHdmiSetVideoMode`/`SetAudioMode` 0; no SceAVConfig resolução, faixa RGB, escala
  da saída na cabeça 1, volume master em `/CONFIG/SOUND/master_volume`, escurecimento como o timer de ociosidade 1 do
  ScePower). No portátil o `sceAVConfigSetDisplayColorSpaceMode` ajusta o espaço de cor do painel (respondia a recusa
  do PS TV). O contexto da captura F8 diz o modelo e o que muda nele. Os arquivos de
  `vs0` próprios do PS TV (target 2) são instalados ao lado do comum, só os que diferem (`vs0_pstv`,
  `ModelSystemFiles`); o modelo PS TV os lê por cima do `vs0`, o portátil nunca, e um firmware instalado antes disso
  precisa ser instalado de novo (a linha `model:` diz). Arquivos que só os pacotes do portátil acrescentam continuam
  visíveis no modelo PS TV. Falta: a conferência com um pacote real (shell e Configurações do PS TV), os dispositivos
  do PS TV (toque "dummy": o mouse continua; os da câmera e do movimento estão feitos), os controles no Android.
- **Light bar:** como no SceDs3, cada processo tem uma cor por porta, mostrada enquanto ele está na frente; sem ela o
  DualShock 4 fica com a cor da porta (azul, vermelho, verde, rosa). O `sceCtrlSetLightBar` chega ao DualShock 4 ou
  DualSense do host pelo SDL; um reset, uma pausa ou o fim do jogo devolvem a cor que o SDL dá àquele jogador, os
  mesmos quatro tons. No Linux o SDL precisa de acesso ao hidraw do controle; sem isso o controle não tem luz aqui.
- **Rede:** um PS TV também tem Wi-Fi, então o modelo responde como um PS TV no Wi-Fi. No cabo, o shell do console
  responde ao `sceNetCtlInetGetInfo` com aparelho 1 (Wi-Fi é 0), o nome de configuração "Ethernet" e `0x80412109` para
  BSSID, SSID, segurança, RSSI e canal (códigos 6 a 11).
- **Outros modelos:** o PCH-1100 difere pelo modem 3G, cujo serviço acabou ("sem modem" é o que sobrou dele). O
  PCH-2000 difere pelo LCD e pelo cartão interno, e os códigos de identidade dele não são conhecidos de uma unidade
  real. Nenhum dos dois muda o que um jogo faz.
- **Impacto:** multijogador local com vários controles (títulos que consultam `sceCtrlIsMultiControllerSupported` e
  leem as portas 1-4; quais títulos, a confirmar), vibração nos controles do host, o software de sistema do próprio
  PS TV e os ajustes dele (resolução HDMI, controles, Ethernet).
- **Tamanho:** [G] (opção de modelo, instalação do `vs0` do PS TV, os controles nos controles do host, destino da
  vibração, HDMI como "um monitor que aceita todo modo").
- **Primeira entrega testável:** opção de modelo do console (num lugar só, `ConsoleIdentity` a partir dela, a
  variável no `EnvVars.cs`). Teste: com o modelo PS TV o `ksceSblAimgrIsDolce` = 1, as chamadas HDMI do AVConfig
  deixam de responder `0x803A0109`, `sceCtrlIsMultiControllerSupported` = 1 e o `sceCtrlGetControllerPortInfo` lista
  um segundo controle do host (roteirizado) na porta 1, e o `sceCtrlSetActuator` nessa porta chega a um destino de
  vibração que grava; com o modelo padrão tudo responde como hoje.

### (b) Microfone

- **O que o firmware faz:** o `SceAudioin` lê o ADC do chip de codec pelo caminho de áudio do Venezia; portas de 16
  bits mono a 16 ou 48 kHz, uma por processo, adotadas pelo AppMgr.
- **Hoje (feito):** a porta entrega o microfone do host (`Host/Microphone.cs`, `Host/MicrophoneFeed.cs`,
  `Hle/Modules/Audio.In.cs`; captura do OpenAL Soft no desktop, `AudioRecord` no Android), reamostrado para a taxa da
  porta, um grain a cada grain/taxa segundos de tempo do guest; com mudo, sem dispositivo ou permissão, ou num processo
  para o qual o microfone não está adotado, silêncio. Antes: as amostras eram sempre zero
  ("virtual microphone (no host capture)").
- **Impacto:** chat de voz em jogos online e no Party, voz no Skype/Near, gravação de voz em apps, mecânicas de jogo
  que reagem a som (títulos a confirmar).
- **Tamanho:** [M]: uma interface de captura do host ao lado da da câmera (`Host/`), uma implementação por sistema
  (WASAPI / PulseAudio ou PipeWire / Core Audio / `AudioRecord` do Android) e uma fonte "nenhuma".
- **Primeira entrega testável:** a interface mais uma fonte roteirizada no teste (uma senoide): o `sceAudioInInput`
  devolve essas amostras no ritmo do grain, o mudo dá zeros e sem fonte dá zeros como hoje.

### (b) Wi-Fi ad hoc

- **O que o firmware faz (3.74):** o `sceNetAdhocInit` abre um socket de enlace de EtherType 0x88C8
  ("SceNetPspAdhoc", tipo 9 do `SceNetPs`) e roda PDP e PTP na própria biblioteca; um grupo é o IBSS cujo SSID o
  NID_F87F9518 monta (prefixo do registro, letra do tipo de id, o id ad hoc de 9 bytes, `_L_`, o nome do grupo); o
  jogo cria ou entra nele pelos modos ad hoc do PSP do diálogo de checagem de rede (CONN 5, CREATE 6, JOIN 7, com o
  nome do grupo). Num IBSS toda estação manda beacons, então a lista de pares são as estações ouvidas.
- **Hoje:** desligado por padrão, como sem par por perto. Com "Ad hoc pela rede local" (`--adhoc-lan=on`; Android:
  Ajustes) o Wi-Fi vira um meio ad hoc compartilhado pelas instâncias (`Host/AdhocNetwork.cs`: UDP para um grupo
  multicast da rede local, TTL 1, e para os endereços de `--adhoc-peer=`; porta 30860, que o firewall precisa
  liberar; sem servidor; cada instância com seu MAC). Os modos PSP do diálogo criam/entram no IBSS do grupo, a lista
  de pares, nome/endereço e o parâmetro seguem o grupo, e os datagramas PDP viajam como quadros de EtherType 0x88C8
  (portas, depois os dados; o cabeçalho do PSP no ar é a conferir). Falta: PTP pelo meio, Matching, o modo ad hoc do
  próprio Vita (`ADHOC_CONN`, `sceNetCtlAdhoc*`, sockets P2P), os títulos de PSP no ScePspemu, servidores da
  comunidade.
- **Impacto:** multijogador local entre duas unidades (`docs/notes/online-features.md` lista Persona 4 Golden,
  Minecraft, Sakatsuku e Soul Sacrifice Delta entre os usuários); depois o ad hoc dos títulos de PSP pelo canal WLAN
  do ScePspemu.
- **Tamanho:** [G]. **Primeira entrega (feita):** duas instâncias do emulador num teste (`AdhocLanTests`) sobre UDP
  de loopback: uma cria o grupo pelo diálogo, a outra ouve o beacon e entra, as duas se listam e um datagrama PDP vai
  e volta.

### (b) GPS / localização

- **Hoje:** desligada por padrão, o aplicativo "sem permissão" (`Hle/Modules/Location.cs`); com a opção de
  localização (`--location=latitude,longitude`, "Localização do celular" no Android) o aplicativo tem permissão e recebe
  essa posição (`Host/Location.cs`); os callbacks de localização a recebem da thread "SceLocationCallback" como no 3.74
  (`Hle/Modules/Location.Callbacks.cs`: a primeira posição e depois a cada `distance` metros). Falta: o serviço de
  localização do PC, os callbacks de direção (o serviço não tem bússola), o caminho do firmware (liblocation LLE contra o provedor do shell, `SceGps` de um modelo 3G).
- **Impacto:** Near, Mapas e os recursos de localização de apps e jogos.
- **Tamanho:** [M]: uma interface de localização do host (Geolocation do Windows, GeoClue, Core Location,
  `LocationManager` do Android) e uma opção de posição fixa. **Primeira entrega testável:** uma posição roteirizada;
  com o aplicativo permitido, o `sceLocationGetLocation` a devolve com o método e a precisão dados; sem fonte a
  resposta continua a de hoje.

### (b) Magnetômetro

- **Hoje:** a amostra de movimento do host traz o campo magnético (magnetômetro do celular, `heading@` no roteiro);
  com o magnetômetro ligado e o campo estável, o `sceMotionGetState` dá STABLE (`Hle/Motion/MotionDevice.cs`). A
  matriz NED é a referência do mundo do driver como o driver_us 3.74 a monta (FUN_8100b380, a cada leitura do campo
  com o magnetômetro ligado, estável ou não): linhas norte, leste e baixo nos eixos do aparelho, com o baixo = a
  aceleração informada (o driver usa o mesmo vetor, sem inverter); com o magnetômetro desligado é a identidade
  constante. O quaternion da fusão só usa o giroscópio e a gravidade no 3.74 (o campo nunca entra nele). A calibração que o atualizador do shell grava fica guardada como no 3.74
  (`sceMotionDevUpdateMagnCalibData` / `GetCurrentMagnCalibData`: 12 palavras e um contador de atualizações; as
  leituras brutas conferem os argumentos como o 3.74). Falta: o anel de registros brutos do driver (o que
  `sceMotionDevRead`/`ReadForMagnCalib` copiam: nenhum ainda).
- **Impacto:** direção da bússola (Mapas, Near, títulos de RA que usam o norte), `magFieldStability` e a matriz NED.
- **Tamanho:** [M]. **Primeira entrega testável:** a leitura de movimento do host ganha campo magnético; um campo
  roteirizado dá a direção e um `magFieldStability` estável no `sceMotionGetSensorState`/`GetState`.

### (b) Teclado e mouse Bluetooth

- **Hoje:** com a opção (`--bt-keyboard-mouse=on`, Configurações > Emulação; Android: Ajustes) o teclado e o mouse
  do host são os dispositivos pareados: `sceHid{Keyboard,Mouse}Enumerate/Read/Peek` como o 3.74 (`Hle/Modules/Hid.cs`,
  `Host/Hid.cs`), com os callbacks de dica notificados; o SceBt os lista (`sceBtGetRegisteredInfo`) e enfileira as
  conexões e desconexões como os eventos 5 e 6 do `sceBtReadEvent` (`SystemServicesVsh.BluetoothEvents.cs`). Os
  controles de consumo (`sceHidConsumerControl*`) respondem como o 3.74 sem nenhum desses pareado; as chamadas de
  controle (`sceHidController*`) respondem 0x803B0004, como o 3.74. Falta: uma fonte do host para as teclas de
  consumo (teclas de mídia) e conferir à mão a tela de Bluetooth do shell.
- **Impacto:** digitar no navegador, no IME e em apps que leem o teclado direto; mouse no navegador.
- **Tamanho:** [M]. **Primeira entrega testável:** o teclado do host oferecido como um teclado pareado (uma opção):
  `sceHidKeyboardEnumerate` devolve um handle e `sceHidKeyboardRead` informa teclas roteirizadas.

### (b) Porta USB de dispositivo (Content Manager, armazenamento USB)

- **Hoje:** o cabo fica desconectado por padrão. `VITASHARP_USB_HOST=mtp` liga um PC emulado para o serviço MTP do
  sistema: quando o libmtp abre a porta USB o cabo entra (`sceUdcdGetDeviceState` com cabo `0x20`, a espera de
  estado e o `sceMtpIfWaitConnect` retornam) e o host abre uma sessão MTP por `sceMtpIfRecvCommand` /
  `sceMtpIfSendResponse` (GetDeviceInfo, depois OpenSession). Ainda não fala com um PC de verdade (sem os comandos
  do Content Manager Assistant, sem cópia de arquivos). Jogos nunca veem o cabo. A linha `usb:` da captura F8 diz
  o cabo, o host e a sessão MTP (`MtpIfTests`).
- **Impacto:** Content Manager com PC ou PS3 (backup, transferência), modo de armazenamento USB, recursos PSP-PS3.
- **Tamanho:** [G] (um host emulado do outro lado do cabo). **Primeira entrega testável:** um evento "cabo
  conectado": o `SceUdcd` passa a `0x20`, a espera de estado retorna e um host roteirizado completa um pedido de
  controle.

### (b) Cartão de memória e eMMC como dispositivos de bloco

- **Hoje:** cada partição é uma pasta do host; o acesso a setores falha como um comando de cartão que falhou. Todo
  acesso cru a setores do cartão de memória e do eMMC vai para o log com quem chamou (`[sectors] ...`: o primeiro de
  cada chamador e operação, todos com `VITASHARP_TRACE_SECTORS=1`), e `VITASHARP_EMMC_IMAGE=<imagem crua>` faz um
  arquivo de imagem servir os comandos de setor do eMMC (lido e gravado; além do fim, 0x8032011F, o
  ADDRESS_OUT_OF_RANGE do cartão como o sdif informa). `VITASHARP_MEMCARD_IMAGE=<imagem crua>` faz o mesmo para o
  cartão de memória (leitura, escrita e apagamento de setores do SceMsif; a capacidade informada é a da imagem; além
  do fim, 0x803D0000). Sobre as duas imagens, o dispositivo `sdstor0:` do `sdstor` serve as partições do bloco mestre
  SCE (setor 0: "Sony Computer Entertainment Inc.", 16 entradas de 17 bytes em 0x50) pelos nomes do sdstor,
  `<int|xmc|mcd>-<lp|pp>-<act|ina|ign>-<os|vsh|user|userext|...|entire>`, como arquivos lidos, gravados e posicionados
  pelas chamadas normais de E/S (`Host/SdstorDevices.cs`, `IoFileMgr.BlockDevices.cs`); um nome sem imagem ou sem a
  partição é ENOENT. O `context.txt` da captura F8 lista cada dispositivo de bloco (tamanho da imagem, partições; nunca
  o caminho). `VITASHARP_GAMECARD_IMAGE=<imagem crua>` põe uma imagem no slot do cartão de jogo (`sdstor0:gcd-...`/
  `ext-...`, host 1 do sdif, inserido): uma imagem sem o bloco mestre é um cartão SD num adaptador do slot (host 1 um
  dispositivo SD, tipo 2, como o sdif identifica um cartão que responde ao ACMD41; só `entire`), uma imagem com ele é o
  dump cru de um cartão de jogo (dispositivo MMC, partições pelo nome); a captura F8 diz o tipo e o tamanho da imagem do
  slot. Uma imagem de cartão (`.vci`/`.psv`, reconhecida pelo cabeçalho) no slot é um cartão inserido: o dispositivo é
  o cartão cru depois do cabeçalho (zeros depois do fim de um `.psv` aparado), as gravações ficam na memória, as chaves
  fazem o papel da autenticação CMD56 (o segredo do cartão do SceSblGcAuthMgr, conferido com o +0xE0 da licença
  presa ao cartão como o SceNpDrm faz) e o gro0/grw0 dele são montados como `gro0:`/`grw0:` (`Host/GameCardSlot.cs`).
  Falta: a lista dos chamadores reais pelos logs dos usuários, o armazenamento USB (sem imagem), os comandos de
  setor SD sobre a imagem do slot (as leituras do próprio sdstor são servidas pela imagem).
- **Impacto:** o que o firmware faz no nível de bloco: formatar o cartão de memória pelos Ajustes, a atualização do
  sistema pelos Ajustes gravando `os0`/`vs0`, homebrew que lê ou grava partições cruas (os drivers de armazenamento
  da cena).
- **Tamanho:** [G]. **Primeira entrega testável:** um log de todo acesso a setor por chamador (para listar os usuários
  reais), depois um arquivo de imagem como base de um dispositivo do `sdstor`: um setor gravado é lido de volta, fora
  do limite responde como o módulo.

## Fora de escopo (c)

- O processador seguro e as chaves por console: o VitaSharp não emula o processador seguro nem deriva chaves. O que
  depende dele (slots de chave do DMAC5, autenticação do cartucho, ativação de licença, decifrar a camada interna do
  `pcbc`) responde como uma unidade de varejo sem o token. É um limite, registrado aqui e no `psp-compat.md`.
- O modem 3G: a unidade emulada é o modelo Wi-Fi, e o serviço 3G não existe mais.
- Hardware de fábrica e de desenvolvimento (Deci4p, o console UART, os ganchos de teste).

## Ordem sugerida

1. Allegrex (item existente, fase 1).
2. Microfone (a menor mudança com o maior efeito).
3. Modelo PS TV (vários controles, vibração, HDMI, software do PS TV).
4. Wi-Fi ad hoc.
5. GPS/localização, magnetômetro, teclado Bluetooth.
6. Execução MeP do Venezia, CELP, armazenamento em bloco, porta USB de dispositivo.
