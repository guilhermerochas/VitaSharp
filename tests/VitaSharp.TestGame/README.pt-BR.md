# VitaSharp test game

*[English](README.md)*

Um homebrew de PS Vita que exercita as partes do sistema que um emulador precisa acertar, mostra OK / FAIL de cada
verificação na tela e grava os resultados num arquivo legível por máquina. Foi feito para testar o emulador VitaSharp
automaticamente e roda do mesmo jeito num PS Vita de verdade com homebrew liberado (instale o `.vpk` por um
gerenciador de arquivos).

É um homebrew comum, feito com o [VitaSDK](https://vitasdk.org) de código aberto: nada de SDK da Sony, cabeçalhos da
Sony ou código descompilado, nenhuma assinatura, licença ou DRM. O pacote é a saída normal do `vita-make-fself` /
`vita-pack-vpk` do VitaSDK (title ID `VSTEST001`, homebrew seguro).

## O que ele verifica

Ao abrir, o app roda todas as verificações uma vez (uns 30 s, mais até 20 s da janela de entrada) e depois mostra um
menu onde cada área pode ser rodada de novo, os valores da entrada podem ser vistos ao vivo e os resultados navegados.

| Área | Verificações |
| --- | --- |
| `gfx` | `sceGxm` direto, desenhado fora da tela e lido pela CPU depois do `sceGxmFinish`: clear, triângulos, strips, fans, linhas, interpolação de cor por vértice, culling CW/CCW, region clip OUTSIDE (só os pixels dentro do retângulo desenhados) e ALL (nenhum), region clip INSIDE (os pixels dentro do retângulo recortados, quatro faixas desenhadas em volta), o recorte do epílogo do vértice só no plano distante (um draw em z -0,5 é desenhado, acima de w é recortado), um draw de blending programável (lê a cor do fragmento) atrás de paredes mais próximas com depth less (só o vão entre elas o mostra) e o mesmo com o programa comum, um draw parcialmente fora do alvo (só a parte de dentro desenhada) e um inteiro fora dele (recortado inteiro, nada desenhado); 28 casos de textura (U8U8U8U8 ABGR/ARGB/X8, U8U8U8, 565 RGB/BGR, 4444, 1555, 2-10-10-10, U8, U8U8, F16x4, paletas P8 e P4, UBC1/2/3, ETC1) nos layouts linear, linear com stride, swizzled e tiled; PVRTC 4 bpp (os quatro pesos de modulação entre as duas cores do bloco); YUV420 em dois e três planos, U ou V primeiro, pelo conversor CSC0 (BT.601 padrão); samplers (point, linear, repeat / mirror / clamp, mipmaps); blending alfa, aditivo e multiplicativo, máscaras de cor; depth less / greater / sem escrita; o plano próximo recorta (um quad invisível que grava profundidade entre o olho e o plano próximo não esconde nada atrás dele, como no The Amazing Spider-Man), a geometria logo dentro dele é desenhada e a que passa do plano distante não; stencil replace + equal; render to texture; render to texture por texturas tiled sobre linhas de tiles inteiras de uma superfície tiled (`render_to_texture_tiled_rows`: as 32 linhas de baixo de uma superfície 64x64, como os passes de bloom do Table Top Tanks amostram os terços de uma superfície; o vizinho `render_to_texture_tiled_top_rows` sobre as linhas de cima); superfícies de cor U8U8U8U8 em cada swizzle (ABGR, ARGB, RGBA, BGRA): as palavras que a CPU escreveu mantidas onde nada foi desenhado, a cor desenhada na ordem de bytes do swizzle, a superfície amostrada como textura do mesmo swizzle; superfícies U4U4U4U4 em cada ordem desenhadas uma vez com uma letra vermelha de alfa 0 e amostradas em três cenas seguintes que só gravam o vermelho (`surface_u4_*_draw`: a palavra na memória tem o vermelho onde o formato diz, que é o que um save state guarda; `surface_u4_*_kept`: a letra aparece todas as vezes, como os textos do HUD de Killzone: Mercenary), e o mesmo nas ordens U5U6U5 e U1U5U5U5 (`surface_u565_bgr`, `surface_u565_rgb`, `surface_u1555_abgr`, `surface_u1555_argb`, `surface_u5551_rgba`, `surface_u5551_bgra`); uma superfície que a CPU reescreveu depois de a GPU usá-la (`surface_cpu_rewrite`: a mesma superfície, `surface_cpu_rewrite_smaller`: uma superfície 64x48 sobre essa memória) começa a cena seguinte com o que a CPU escreveu, e uma que a CPU não tocou mantém os pixels da GPU (`surface_gpu_kept`); um mesmo objeto de textura desenhado de novo depois que a memória dele mudou mostra o conteúdo novo: reescrita pela CPU antes de cada desenho (`texture_rewrite_same_set`) ou renderizada por uma cena (`texture_rendered_same_set`), e o vizinho desenhado de novo sem mudança (`texture_unchanged_same_set`); uma textura sobre a memória de um alvo de renderização antigo mostra o que a CPU escreveu ali depois da cena: o alvo inteiro (`texture_over_old_target`), só a metade de baixo, com o desenho da cena acima (`texture_over_old_target_part`), e o alvo liberado com a memória alocada de novo para a textura (`texture_over_freed_target`), e o vizinho, renderizado de novo depois da CPU, mostra o desenho (`texture_over_old_target_rendered`); bordas com MSAA 4x; programmable blending de programas native-colour (`write_*` / `fetch_*`: um programa escreve palavras de saída constantes, um segundo na mesma cena lê o pixel de volta pela cor do fragmento e faz XOR; as palavras têm de voltar com os bits exatos): palavras U32x2 com metades NaN / Inf / NaN sinalizador em F16F16F16F16 (decalques do Call of Duty: Black Ops Declassified), uma palavra U32 em F16F16, e os vizinhos que não podem mudar, metades F16x4 em F16F16F16F16 e U8x4 em A8B8G8R8. Esses programas são montados em `src/test_graphics_fetch.c` a partir do cabeçalho do `color_f` pré-compilado, com instruções USSE codificadas à mão (LIMM, VBW); o plano near (`near_*` / `far_*`, `src/test_graphics_near.c`): um retângulo em z de recorte -1,5 (z de tela -0,25, na frente do plano near) é desenhado quando o programa de fragmento escreve a profundidade (DEPTHF, as salas do Zero Time Dilemma: `near_depthf_drawn`) e recortado quando não escreve (o quad no olho do The Amazing Spider-Man: `near_plain_clipped`); um programa DEPTHF dentro do volume é desenhado (`near_depthf_inside_drawn`) e um além do plano far continua recortado (`far_depthf_clipped`). O programa DEPTHF é o `color_f` pré-compilado com uma instrução codificada à mão a mais (DEPTHF pa0.x). Os mesmos quatro casos decidem o caminho da Mali numa GPU de desktop: rode com `VITASHARP_GPU_PROFILE=mali` (sem shaderClipDistance; as pipelines DEPTHF fazem depth clamp e descartam depois do plano distante) e o resultado tem de ser o mesmo; uma superfície de profundidade/estêncil renderizada em dois tamanhos (`src/test_graphics_depthload.c`, 64x64 e depois 64x32 sobre a mesma memória, com gravação forçada): o alvo 64x64 que a carrega à força pega, nas 32 linhas de cima, a profundidade que a cena 64x32 mais nova gravou e mantém a sua embaixo (HUD do Injustice: `depth_forceload_newer_image`), e o vizinho, o alvo 64x32 que a carrega depois de ter gravado por último, mantém a sua profundidade (`depth_forceload_newest_kept`); cenas que amostram a sua própria superfície de profundidade (`src/test_graphics_owndepth.c`, alvos 4x, com gravação forçada, sem troca de buffer do display entre elas): a cena vê a profundidade com que começou, não a que desenhou, também logo depois de outra cena que a amostrou (a partida do FIFA 13: `depth_own_sample_two_scenes`, no VitaSharp com um perfil de GPU por tiles: `--phone-profile`), uma cena que amostra antes de desenhar vê o que a anterior gravou (`depth_own_sample_stored`), e o vizinho, as duas cenas amostrando antes de desenhar (`depth_own_sample_first`); cores C10 (`src/test_graphics_c10.c`): uma cor iterada C10 (dois registradores) multiplicada por ela mesma com operandos do SOP2M numerados 64 (bit 6 = seleção de formato C10, como os sprites do Front Wars) e desempacotada para F16 desenha branco (`c10_colour_sop2m`), e o vizinho, uma cor U8 com operandos U8, também (`u8_colour_sop2m`); os registradores globais de posição do pixel (`src/test_graphics_global.c`): um programa de fragmento cuja cor é G23 (QUADRANTX, o x do pixel dentro do tile 16x16, como o passe de luminância do Killzone Mercenary endereça as suas gravações) desenha 5 em x 5 (`global_quadrantx_pixel5`), 0 em x 0 (`global_quadrantx_pixel0`) e 5 em x 21 no segundo tile (`global_quadrantx_tile1`), e o vizinho sem registrador global desenha o seu imediato 7 (`global_none_immediate`); o registrador de tile G43 por um pack de bytes desenha o x do tile a partir do byte 0 (`global_tilexy_x`: 1 no pixel (21, 40)) e o y a partir do byte 1 (`global_tilexy_y`: 2 ali, `global_tilexy_y_tile1`: 0 em (21, 8)), como as classes de luz do Killzone Mercenary o leem; um plano de stencil gravado por um programa de fragmento e carregado pela cena seguinte, em que cada classe mostra o seu retângulo (`stencilmem_class1`, `stencilmem_class2`), a classe 0 não aparece (`stencilmem_class0_none`) e uma segunda carga lê o mesmo (`stencilmem_reload`), e uma transferência em parte do plano depois das gravações muda as linhas dela (`stencilmem_fill_band`) e nenhuma outra (`stencilmem_fill_keeps`; o GXP é montado à mão e estes seis resultados ainda não foram confirmados num Vita); passes encadeados por regiões de um alvo numa cena (`chain_*`, `src/test_graphics_chain.c`, quads posicionados pelos vértices com um programa de vértice de passagem montado no arquivo): um passe lê o que um passe anterior da mesma cena escreveu em outro lugar (bloom do Call of Duty: Black Ops Declassified: `chain_reads_earlier_pass`), e cada passe de uma cadeia de três também (`chain_of_three_passes`); os vizinhos que não podem mudar: um passe que amostra a área que escreve lê o conteúdo do início da cena (mapa de ambiente do Killzone Mercenary: `chain_own_area_scene_start`) e um passe preso a uma metade pelo viewport lê a outra metade como desenhada até ali (Croixleur Sigma: `chain_half_viewport`); planos de recorte do usuário (nenhum, 0, 0-3 e com buraco: só o 1, só o 3, 1-2, 0 e 2) por um programa de vértice montado pelo próprio TestGame (`gfx_draw_clip_planes`); a mesma cadeia pelos terços de uma superfície tiled, cada terço amostrado como textura tiled sobre a sua fileira de tiles inteira (bloom do Table Top Tanks: `chain_tiled_thirds`), e o vizinho, um terço que amostra a si mesmo, lê o conteúdo do início da cena (`chain_tiled_own_third`); a cadeia de novo com quads cujo programa de vértice transforma a posição por uma matriz uniforme, como fazem os programas de bloom do Table Top Tanks (`chain_tiled_thirds_matrix`); cenas presas atrás do display (`held_*`, `src/test_graphics_held.c`): quatro cenas no buffer que o display mostra desenham de um vertex buffer que o teste mantém, e depois o display troca de buffer: o buffer sem mudança em três kicks é desenhado (a geometria estática do estádio do FIFA 13: `held_static_geometry`), reescrito entre dois kicks o kick seguinte desenha os vértices novos (`held_rewritten_between_kicks`), e reescrito depois do último kick nenhuma cena o desenha (o pool de vértices do vita2d: `held_rewritten_after_kick`); depois uma cena presa em cada um de seis quadros desenha um retângulo de cada página de um buffer de vértices de oito páginas e só a sexta página é reescrita antes da última: o retângulo dela sai com a cor nova (`held_partial_rewrite`) e os outros sete saem iguais (`held_partial_rewrite_kept`); cenas presas sobre um index buffer: sem mudança desde quadros anteriores (`held_index_kept`), reescrito antes do kick seguinte (`held_index_rewritten`) e reescrito logo depois de um kick, que ainda desenha os índices antigos (`held_index_rewritten_after`), e reescrito por outra thread antes do próximo kick, com os vértices que eles indicam reescritos logo depois dele (`held_index_rewritten_thread`); uma cena presa cujo pool é reescrito logo depois do `sceGxmBeginScene` seguinte desenha o pool do seu kick (`gxm_held_kick`, também quando o GPU worker faz a cópia, `VITASHARP_GXM_KICK=worker`) e a cena seguinte o reescrito (`gxm_held_kick_next_scene`); os setters de vínculo por draw (`gxm_bindings_*`, `src/test_graphics_bindings.c`, código do guest no celular e no perfil de celular do PC): uma textura trocada entre dois draws (`gxm_bindings_texture_first`, `gxm_bindings_texture_switched`), dois vertex buffers trocados entre draws (`gxm_bindings_stream_switched`), índice 16 / 14, ponteiro NULL e contexto NULL recusados com INVALID_VALUE / INVALID_POINTER (`gxm_bindings_errors`) e um draw depois deles (`gxm_bindings_after_errors`), um desenho e um estado de fragmento pré-computados desenhados em duas cenas com a textura e os vértices reescritos entre elas (`gxm_bindings_precomputed_calls`, `gxm_bindings_precomputed`, `gxm_bindings_precomputed_set`); cenas gravadas em rodízio por três threads, cada uma no seu núcleo, no mesmo alvo, com um quadro da tela enfileirado a cada três cenas (`src/test_graphics_threads.c`): toda cena começou e terminou (`gxm_threads_recorded`), nenhuma cena some (`gxm_threads_no_scene_lost`), elas chegam ao alvo na ordem em que foram gravadas (`gxm_threads_order`) e cada uma exatamente uma vez (`gxm_threads_once`); um programa de fragmento liberado e criado de novo a cada quadro por 300 quadros (`src/test_graphics_programs.c`): nenhuma chamada falha (`gxm_programs_recreated`), cada um desenha a sua cor (`gxm_programs_draw`) e um criado antes deles ainda desenha depois (`gxm_programs_kept`) |
| `exposure` | o laço de luz de um jogo: uma imagem escura de três luminâncias conhecidas reduzida a 30x17 floats em (128, 162) de um alvo 384x512, um float nos quatro bytes de cada pixel, lida pela CPU e transformada pela média na exposição do quadro seguinte, quatro quadros. Cada float é o desenhado (`exposure_block_values`), a exposição é a das luminâncias conhecidas com margem de 0,5 % (`exposure_settles`) e a imagem seguinte também (`exposure_next_frame`); um bloco 32x16 em pixels inteiros é o vizinho (`exposure_whole_pixels`). É como o Killzone Mercenary mede a própria imagem: na resolução interna 0,75x a última coluna do bloco não era desenhada e o jogo ficava escuro |
| `visibility` | testes de visibilidade do GXM lidos pela CPU, num alvo pequeno como o que o Killzone Mercenary usa: 16 caixas de um pixel em todas as posições de um bloco 4x4 de um alvo 384x192, com SET (`visibility_one_pixel_set`) e INCREMENT (`visibility_one_pixel_increment`), uma caixa 20x10 que conta 200 pixels (`visibility_large_box`) e as mesmas caixas atrás de um objeto, que respondem 0 (`visibility_hidden`). Na resolução interna 0,75x uma caixa de um pixel podia não cobrir centro nenhum e respondia 0 |
| `input` | `sceCtrl` peek e modo de amostragem, analógicos em repouso; todos os botões, os dois analógicos, o toque da frente e de trás e uma inclinação vistos numa janela de 20 s (acaba antes quando tudo foi visto; START+SELECT para; na execução automática também dura pelo menos 600 quadros apresentados, porque a entrada roteirizada é dada por número de quadro e um host ocupado os apresenta devagar, e uma execução travada é cortada em 300 s e reportada como timeout, não como botões não apertados); info dos painéis de toque; uma leitura de movimento entre a parada e o início recusada (`motion_read_needs_start`: 0x80360206); estado do sensor de movimento e 1 g em repouso; 32 registros crus do sensor (`sceMotionGetSensorState`, o que um rastreador de AR lê) com o console parado: cerca de 1 g cada, giro parado, nenhum salto acima de 0,25 g entre registros, tempos crescentes; o bloqueio de contato do `SceSystemGesture` (um toque com `info` 1 sai uma vez no estado 4 e não começa outro primitivo até ser solto) e o toque comum que não muda (BEGIN, ACTIVE, END); o bloqueio do painel por atraso (uma amostra mais de 200 ms depois da do update anterior, pelo `timeStamp` que o teste escreve, bloqueia o contato: estado 4 uma vez, com 3 quadros apresentados no meio; 150 ms continua ACTIVE; um quadro por update a 300 ms, jogo lento no host, continua ACTIVE); os argumentos NULL dele (buffer de eventos NULL, capacidade 0 ou retângulo NULL no recognizer dão 0x80890001; buffer e retângulo válidos continuam dando 0); IDs de primitiva da `libsystemgesture` (`test_input_gesture.c`): dois dedos na frente (ids de toque 5 e 9) e um atrás (id 70) numa atualização são as primitivas 5, 9 e 0x146 (`(porta << 8) \| id do toque`, como o FW 3.74) nas próprias posições, BEGIN, ACTIVE e END, e um id 70 sozinho na frente é a primitiva 70; uma tela com todos os valores ao vivo |
| `audio` | portas MAIN 48 kHz e BGM 44,1 kHz do `sceAudioOut` tocando um tom de 1 kHz e outro de 1,5 kHz ao mesmo tempo em duas threads, o período de bloco de cada uma (nunca mais rápido do que a porta toca; o quanto mais lento é informado, porque depende da carga da máquina), chamadas de volume e config, erro de taxa inválida, amostras restantes, porta VOICE mono; streams do NGS alimentados por um leitor de baixa prioridade, livre para rodar em qualquer núcleo, com os outros núcleos ocupados: todo bloco é reposto a tempo (`ngs_stream_refilled_*`), e o clipe anunciado à thread de som já tem o primeiro bloco quando ela olha (`ngs_stream_splice_header_then_block`: a narração do FIFA 13 repetia as últimas palavras), também quando cada thread acorda pelo próprio relógio e nenhuma é acordada entre os dois passos (`ngs_stream_splice_nobody_woken`; `ngs_stream_splice_two_loaders`: com uma segunda thread de carregamento da mesma prioridade); uma thread de desenho que divide o núcleo 0 com uma de som, com os outros dois núcleos ocupados por threads próprias: ela fica fora do núcleo no máximo o tempo em que o som trabalha (`draw_share_beside_sound`: o tempo, as paradas e a maior delas; mais que isso é SKIP, porque uma máquina ocupada também para threads); roteamento do NGS: uma voz simples (duas saídas) tocando PCM16 chega ao buss master pela saída 1 como pela saída 0 (`ngs_output1_reaches_master`, `ngs_output0_reaches_master`: o Rayman Legends roteia os efeitos sonoros pela saída 1), um buss mixer (uma saída) roteado pela saída 1 não leva nada (`ngs_buss_output1_silent`); o codec de voz G.729 (sysmodule interno 0x80000004) carregado, um quadro decodificado e 80 amostras codificadas em exatamente um quadro de 10 bytes (`g729_hle_without_firmware_*`: sem o firmware o VitaSharp responde em HLE, com ele o módulo libg729 do firmware); uma voz NGS em laço cujos blocos a thread de menor prioridade lê de um arquivo (`src/test_ngs_deadline.c`), com os núcleos livres (`ngs_deadline_free_delivered`) e atrás de três threads que prendem os três núcleos juntas por 25 ms a cada 40 (`ngs_deadline_cores_taken_delivered`): todo bloco é lido inteiro e em ordem; um bloco ouvido atrasado é SKIP com as medidas (blocos atrasados, maior reposição, maior leitura), porque a velocidade do cartão do console não é conhecida |
| `video` | `sceAvPlayer`: ativo desde o init (antes da fonte), um filme H.264 de 4 s com quadros B e AAC na fila e sem leitura por 2 s (o decodificador corre na frente com a fila cheia), depois tocado até o fim: todas as imagens em ordem até a última, quadros de áudio, `sceAvPlayerIsActive` 0 no fim; uma segunda rodada pula o filme no meio (`sceAvPlayerStop` retorna, o player fica inativo logo depois, `sceAvPlayerClose` retorna); ritmo e pulos como a libsceavplayer 3.74: um `GetVideoData` por vblank recebe todas as imagens, com os timestamps só andando para frente (`paced_*`), quem chama atrasado recebe a próxima imagem a cada chamada, sem pular nenhuma (`late_one_picture_per_call`), e um laço que pula de volta para 1,5 s sempre que o `sceAvPlayerCurrentTime` passa de 3 s vê o tempo do pulo no `CurrentTime` logo depois do pulo, um segundo pulo na hora recusado com 0x806A0002, nada de antes de 1,5 s depois de um pulo e um pulo por volta, com as imagens animando (`jump_*`); a biblioteca de exportação de vídeo (sysmodule 0x32) é recusada a um jogo (0xC05A1000, FW 3.74: só programas do sistema e não-jogo) e o filme do jogo continua com o mesmo tamanho (`export_from_file_refused_for_a_game`) |
| `camera` | A câmera traseira lida como um jogo de AR lê (câmera traseira, 640x480, ABGR = formato 5, 60 fps, buffer dado no open, `sceCameraRead` esperando o próximo quadro): open e start retornam 0, três leituras dão cada uma um quadro novo (status 0, número do quadro subindo, `back_frames_advance`), o quadro é ABGR com o byte de alfa 255 (`back_abgr_alpha`), stop e close retornam 0; a câmera frontal segue o mesmo contrato (`front_*`) |
| `files` | `sceIo` mkdir, gravação / leitura de 64 KB, `getstat` tamanho / tipo / data, `lseek` set / end / cur, append, `dopen` / `dread`, rename, remove, rmdir, erro de arquivo inexistente; um arquivo lido só em parte (4 KB de 64 KB) ao lado de um lido até o fim (o `io_failures.txt` da captura F8 diz até onde cada arquivo aberto foi lido: conferido por `LibretroCoreTests.TheTestGameCaptureSaysHowFarEachFileWasRead`, abaixo); leituras de `app0:` (e que ele é só leitura); sem cartão no slot: `gro0:` não montado (`getstat` e `dopen gro0:app` falham); gravação / leitura em `savedata0:`, criar slot de save / ler parâmetros; remoção de save como o apputil 3.74 (lista vazia ou item inválido — `sce_sys`, prefixo `savedata0:`, `..` — recusados sem apagar nada, itens válidos apagados com caminho inexistente aceito, o caminho vazio esvazia o `savedata0:` mas mantém a raiz, o `sce_sys` e os parâmetros dos slots); o diálogo de save do sistema |
| `dlc` (roda com `files`) | conteúdo adicional visto pelo jogo, com pastas de conteúdo sintéticas que o teste cria em `ux0:addcont/VSTEST001` e apaga (nenhum conteúdo real, nenhuma licença; SKIP quando o app não pode gravar lá): `sceAppUtilDrmOpen` de uma DLC instalada, leitura de um arquivo por `addcont0:`, fechar e abrir de novo, abrir duas vezes é 0x80010078 (a tabela do processo no SceAppMgr) e fechar o que não está aberto 0x80100604; DLC ausente falha; nome inválido, nome NULL e ponto de montagem fora de `addcont0:`-`addcont2:` dão 0x80100600 (apputil 3.74); uma DLC instalada com o jogo rodando abre na hora e uma removida (a exclusão pelo shell) não abre mais; `sceAppUtilAddcontMount` recusa ID de título fora de quatro maiúsculas e cinco dígitos e NULL (0x80100600) e falha sem o conteúdo; `sceAppUtilAddcontUmount` sem nada montado dá 0x80100604; o lado do download: `sceAppUtilBgdlGetStatus` sem rede (fila vazia, o tipo passado é mantido; tipo 2 ou NULL 0x80100600) e os erros de argumento do `sceAppUtilStoreBrowse` (tipo 6, NULL; a loja em si não é aberta: no console ela sai do app) |
| `threads` | criar / iniciar thread / status de saída, uma thread com pilha de 4 MiB criada e apagada 512 vezes (a pilha volta com a thread: `delete_gives_back_stack`), uma thread que termina com `sceKernelExitDeleteThread` devolve a pilha antes de a thread que espera o fim dela rodar de novo: a próxima thread com o mesmo tamanho de pilha recebe a mesma pilha, 20 vezes seguidas (`exit_delete_stack_back_before_wake`), mutex (duas threads, try-lock, recursivo), mutex leve, semáforos (produtor / consumidor, poll, info, timeout), event flags (espera AND, poll OR + clear, set / clear), message pipe (32 mensagens em ordem, try-receive vazio; um pipe de tamanho 0 sem buffer: Try send sozinho não move nada, um send vai direto a um receptor esperando, um receive com poll e um bloqueante pegam em ordem os dados de um emissor esperando), variável de condição, uma thread de prioridade maior que só faz chamadas ao serviço de troféus (IPC) termina depois que a thread que a iniciou registrou o início, uma thread de prioridade menor ou igual iniciada em outro núcleo lê como 1 o byte que a criadora liga logo depois do início (a thread de áudio do Rayman Legends), um sinal que dá a volta num anel de três threads 200 vezes, cada thread no seu núcleo e trabalhando depois dele (`signal_ring`: cada sinal pego uma vez; a volta mais lenta é informada, e uma acima de 80 ms, como as de três threads esperando o progresso umas das outras, vira SKIP), `sceKernelDelayThread` de 1 / 10 / 100 ms (nunca volta antes do pedido; o atraso é informado, porque depende da carga da máquina), RTC contra o relógio do processo, tempo do processo monotônico; prazo da rodada de um mixer (uma thread de saída dorme 11 ms e sinaliza um mixer por um semáforo esperado em esperas de 500 us, como o pthread-embedded; cada rodada passa quatro tarefas de código VFP short-vector a threads de trabalho: toda rodada, a primeira inclusive, termina dentro dos 11 ms em tempo do guest, e os resultados vetoriais mostram que o comprimento do vetor valeu); latência para acordar em tempo do guest (do sinal de um semáforo até a thread que espera rodar de novo, com espera simples e com esperas de 500 us em laço, e o atraso de esperas de 500 / 1000 us: p50 / p99 / máx, p99 dentro de 1 ms); quatro esperas de 1 ms seguidas (as esperas de 1 ms de uma rodada de mixer do pthread-embedded): nunca menos de 4 ms, mediana dentro de 4,4 ms (um timer do host meio milissegundo atrasado dava 4,5-4,6 ms); um runtime gerenciado recebendo aborts como o Mono (`SceKernelForMono`: uma thread esperando em `sceKernelWaitExceptionForMono`): os preloads (PLD / PLI) de uma cópia Thumb além do bloco, em memória não mapeada, nunca abortam e o runtime não recebe nada; uma leitura de verdade de endereço não mapeado vai ao runtime, que retoma a thread no seu handler; o código ARM do JIT do Mono lendo campo de objeto nulo vai ao runtime, que o manda a uma função Thumb dele com CPSR.T ligado e sp - 0x10, como faz o runtime do PlayStation Mobile (`psm_jit_null_to_thumb_throw_path`); uma thread que salta para endereço sem código (pc e lr = 0x10) toma um abort de prefetch que vai ao runtime que espera os aborts de prefetch do processo, com pc e lr como estavam, e termina no handler do runtime (`prefetch_abort_jump_to_0x10`); um VMSR que mantém o modo do FPSCR e só escreve as flags acumuladas, 60000 vezes (`vfp_vmsr_same_mode_store`: as flags voltam como escritas e a próxima operação VFP roda nesse modo: o FZ zera uma soma de denormais, o arredondamento para zero faz o VCVTR de 2,5 dar 2); resultados NaN do VFP no modo IEEE, 60000 vezes cada para que todo backend de CPU os rode: o sinal e a ordem dos NaN de VMLA / VMLS / VNMLA / VNMLS / VNMUL / VNEG, e o NaN padrão que um produto gera (-inf * 0: 0x7FC00000, negado por VMLS / VNMLA; VMUL / VNMUL também: 0x7FC00000 / 0xFFC00000), e o NaN padrão 0x7FC00000 que uma soma gera (inf + -inf no VADD / VSUB e na soma do VMLA) ao lado de inf - -inf, que continua inf; o modo de arredondamento do FPSCR (`vfp_round_mode_*`: VDIV 1 / 3, VADD 1 + 2^-24, VMUL e VSQRT arredondados para +infinito, -infinito ou zero conforme o RMode, uma diferença zero exata -0 para -infinito, e as mesmas operações ao mais próximo, que não podem mudar), e o NaN padrão 0x7FC00000 que uma divisão ou uma raiz quadrada gera (0 / 0, -inf / inf, sqrt(-1), sqrt(-inf): `vfp_vdiv_default_nan`, `vfp_vsqrt_default_nan`) ao lado dos resultados que não podem mudar (-1 / 0, sqrt(-0), sqrt(4), um operando NaN do VDIV); registradores do guest guardados pelos backends da CPU entre blocos (`jit_state_*`: um laço com onze valores vivos, o mesmo laço com uma chamada HLE a cada poucas voltas, duas threads rodando-o ao mesmo tempo com pausas no meio: todo checksum igual ao que o mesmo código C dá num PC; no PC isto confere os resultados do backend x64, os registradores fixos do ARM64 são conferidos pelos testes unitários no qemu-arm64 e no celular); flags de condição postas antes de uma chamada ou de um salto do guest e lidas depois (`jit_state_flags_*`: hi, mi, vs e o carry do adc, numa thread e em duas que se alternam, iguais à mesma conta em C; código escrito fora de todos os módulos, executado, reescrito e executado de novo (`jit_state_code_outside_modules`); cargas e gravações VFP de 64 bits (`jit_state_vfp_*`): produtos de matrizes 4x4 com VLDM, multiplicações NEON por escalar e VSTM em matrizes alinhadas só a 4 bytes, iguais ao mesmo produto em C, e cópias de 32 bytes com VLDM/VSTM em cada deslocamento de palavra em volta de um limite de página, com os bytes vizinhos intactos; sequências de VSTM, STM e gravações simples pela mesma base em volta de um limite de página, com todas as palavras conferidas, antes e depois de o programa ter um tratador de falha de memória (`jit_state_store_groups_no_handler`, `jit_state_store_groups`); no celular isto cobre as flags guardadas nas do host); código que o próprio programa escreve (`vm_code_*`): funções ARM e Thumb na memória de `sceKernelAllocMemBlockForVM`, executadas, reescritas no mesmo endereço, sincronizadas com `sceKernelSyncVMDomain` e executadas de novo 150 vezes, um bloco que desvia para um bloco reescrito ou continua nele, uma instrução trocada no meio de uma função longa com acessos à memória, chamadas de outra thread depois da sincronização, e uma função vizinha na mesma página que uma terceira thread chama o tempo todo e que não pode mudar; funções cuja tradução pode vir de uma execução anterior (`code_store_*`, rodar o jogo duas vezes com a mesma pasta de dados e `VITASHARP_JIT_CODE_STORE=1` num host ARM64): chamadas e retornos, cadeias de condições, um contador exclusivo, NEON com saturação, e código em memória de VM no mesmo endereço com outro conteúdo a cada execução; e um desvio que toma um lado na primeira execução com uma pasta de dados e o outro lado na seguinte (`code_store_other_side`, para `VITASHARP_PRECOMPILE_LISTED_ONLY=1`: o que a execução anterior não tomou ainda roda certo), ao lado de um que toma sempre o mesmo lado (`code_store_same_side`) |
| `system` | hora local do RTC, tick, resolução, anos bissextos, dias do mês, dia da semana, ida e volta do tick; parâmetros do sistema (idioma, botão de confirmar, formato de data / hora, fuso, horário de verão, tamanho do nome de usuário); bateria e clocks; os callbacks de energia (avisados na hora do registro só com os bits que um jogo pode ver, os erros do ScePower para um segundo registro, um UID que não é callback e um que não está registrado); taxa de atualização da tela e 30 vblanks (nos relógios do console: toda espera num vblank novo, alguma no seguinte (até 300 esperas com a máquina ocupada), o tempo do processo batendo com os vblanks vistos, lidos em pares sem preempção; quantas esperas atrasaram é informado); uma espera por polling do vcount (um callback de display girando em `sceDisplayGetVcount`, como o do Wipeout 2048) termina no vblank seguinte (`display_vcount_poll_next_vblank`: alguma de até 300 esperas; com o ritmo em dívidas grandes o vcount pulava 8); memória livre e modelo; módulo de rede, estado do `sceNetCtl` (sem tráfego); PTP do ad hoc do PSP sem rede ad hoc (`adhoc_ptp_no_medium`: `sceNetAdhocPtpOpen` abre, um `sceNetAdhocPtpConnect` não bloqueante dá WOULD_BLOCK, um envio antes de qualquer conexão NOT_CONNECTED, o fechamento 0); as syscalls do registro (`sceRegMgrGetRegVersion`, as de callback, e o reset / backup / restore `sceRegMgrResetRegistryLv`, `sceRegMgrDbBackup`, `sceRegMgrDbRestore`) recusadas a um jogo (0x80010058); o compilador de shaders do sistema (`sceSysmoduleLoadModule` 0x3E) recusado a um jogo (0xC05A1000); os ajustes HDMI do PS TV (`sceAVConfigHdmiSetResolution`, `sceAVConfigHdmiGetMonitorInfo`) recusados a um jogo (0x80010058, o bloco intacto: a informação do monitor que um programa do sistema lê depois de aplicar a resolução não chega a um jogo); as chamadas do SceAppMgr só de programas do sistema recusadas ao app (`sceAppMgrSuspendUntilActivated`, `sceAppMgrEnableCoredumpForTest`) e as montagens de dados do PlayStation Mobile (`sceAppMgrAppDataMountById` 106/107, 0x80800009 antes de ler os argumentos), as montagens do shell (`sceAppMgrAppDataMountById` 110, `_sceAppMgrTrophyMount` 302: 0x80800009, também sem argumentos) enquanto a pasta de fotos (`sceAppMgrAppDataMount` 100) continua montando e desmontando; o cache do aplicativo (`sceAppMgrWorkDirMountById` 205, o que a montagem `cache0:` do apputil chama) pedido com outro título monta o `ux0:cache/` do título do próprio app, como o SceAppMgr 3.74 (`appmgr_cache_mount_own_title`: um arquivo gravado por ela fica em `ux0:cache/VSTEST001`, não no título pedido); pedidos de abertura por URI (`sceAppMgrLaunchAppByUri`/`2` com um esquema que ninguém trata: resposta 0, nenhum aviso sem callback do parâmetro de lançamento, e o callback do parâmetro avisado uma vez com 0x8080201B quando há um); as syscalls do vídeo MagicGate e do Marlin (SceMgVideo, SceMarlinHci: abrir e liberar, lock e unlock do mutex, tipo de chave, objeto de chave, estado) recusadas a um jogo (0x80010058); o Near sem shell (`sceSysmoduleLoadModule` 0x2B, `sceNearInitialize` 0, nenhum vizinho e nenhum presente descoberto: o que um console sem o servidor Near responde; com o shell e o serviço do NPXS10032 de pé, respondem o cliente e o serviço do próprio firmware); o dispositivo de bloco do slot do cartão de jogo (`sdstor0:gcd-lp-ign-entire`) não chega a dispositivo nenhum sem imagem no slot (`sdstor_gcd_not_found_without_image`; o slot com imagem, um cartão SD num adaptador ou o dump de um cartão de jogo, é coberto pelo `SdstorBlockDeviceTests`); a lista de amigos do SceNpBasic (`npbasic_friend_list_contract`: antes do `sceNpBasicInit` 0x80551D04, uma segunda inicialização 0x80551D05, inicializado a contagem é 0, um início depois de 99 0x80551D02, depois do `sceNpBasicTerm` 0x80551D04 de novo, como responde o np_basic do FW 3.74); a checagem de loja vazia deslogado (`commerce2_empty_store_check_signed_out`: `sceSysmoduleLoadModule` 0x18, `sceNpCommerce2StartEmptyStoreCheck` com categoria válida 0x80550006 SIGNED_OUT e `*isEmpty` intocado, tipo 3 ou `isEmpty` NULL 0x80550F03, a parada 0; logado com os serviços locais a checagem responde 0 e `*isEmpty` 1, coberto pelos testes unitários); a biblioteca de mensagens (`sceSysmoduleLoadModule` 0x26, `sceNpMessageInit` / `sceNpMessageTerm`, `npmessage_init_hle_without_firmware`: sem o firmware o VitaSharp responde em HLE, 0 e 0; o módulo np_message do firmware, no console ou com o firmware instalado, recusa este jogo de teste, que não tem `NP_COMMUNICATION_ID`, com 0x80551E08, e o Term dá 0x80551E02); o cabo USB nunca visto por um jogo (`udcd_state_cable_unplugged_for_game`: `sceUdcdGetDeviceState` recusado, 0x80010058 no console, ou respondido sem o bit de cabo conectado 0x20 em +8, também com o host USB do emulador para o Gerenciador de Conteúdo do sistema ligado); diálogo de mensagem; diálogo do IME; as fontes do sistema do ScePvf (jpn0 e ltn0 abrem e têm letras, também sem o pacote de fontes) |
| `kplugin` | o módulo de kernel e os plugins de usuário do próprio jogo de teste (ver [Plugins](#plugins)) listados numa configuração de plugins, lidos de volta pelos exports deles: syscalls no módulo de kernel com quatro argumentos e um resultado, um tamanho recusado, uma string de usuário copiada para dentro e para fora, um buffer de usuário lido e um NULL recusado; qual configuração foi lida (ur0:tai ou ux0:tai, pelo caminho que o gerenciador de módulos guarda); o processo e o title ID de quem chama, como o kernel vê; os módulos do `*KERNEL` iniciados na ordem do arquivo, um módulo cujo module_start falha e um que pede para não ficar, os dois descarregados, um módulo que importa uma biblioteca que ninguém exporta nunca iniciado, um arquivo ausente e um corrompido pulados sem parar o boot; um bloco de memória de kernel, o status de saída de uma thread de kernel e uma thread de kernel residente; um gancho no export de um módulo de kernel e no import dele, código sobrescrito com a cópia do domínio de texto e os caches limpos, dados injetados e liberados; o plugin do `*ALL` e o da seção do título carregados no processo (na lista de módulos dele, depois dos módulos de kernel), o da seção de outro título não, nenhum módulo de kernel na lista do processo; a syscall de um plugin de usuário no module_start dele, a busca do módulo principal, o gancho no import do módulo principal e no export de outro plugin. Com os plugins esperados desligados, as mesmas chamadas não podem achar nada: nenhuma resposta, nenhum gancho, nenhum módulo de plugin no processo |
| `perf` | uma cena GXM pesada (uns 6000 triângulos girando com depth test, quatro camadas alfa de tela cheia, texto) com contador de fps / tempo de quadro: fps médio (OK a partir de 29), pior quadro, quadros acima de 34 ms. 5 s na rodada automática, onde são só medidos (SKIP com o valor: o fps de um emulador depende do host e da carga dele) e a checagem é a cena desenhar; 60 s pelo menu, que aprova ou reprova |
| `bench` | uma cópia sintética da thread de desenho de um jogo grande, para medir a velocidade do emulador sem jogo (`src/test_bench.c`, [docs/notes/testgame-bench.md](../../docs/notes/testgame-bench.md)): por quadro uma cena com 287 draws pré-computados (`sceGxmPrecomputed*StateSetAllUniformBuffers` + `sceGxmDrawPrecomputed`, cada um com o seu uniform buffer de 16 KB, uma paleta de ossos) e 273 draws imediatos (vertex streams, uniform buffers, troca de textura, uniform buffers padrão, buscas no shader patcher, o tempo do processo), e um laço de skinning em código VFP/NEON (VLDR / VMLA / VSTR) que escreve as paletas. O programa com uniform buffer é o programa de vértice de textura pré-compilado com a matriz movida para o buffer 0 como array, então o emulador copia 16 KB em cada um desses draws (uns 5,6 MB por quadro, como o jogo medido). Na rodada automática desenha 10 quadros: `bench_setup` e `bench_draws` (toda chamada GXM devolveu 0) são OK ou FAIL, `bench_frame_time` é só medido (SKIP). O `build/testgame-bench.sh` roda só esta área por centenas de quadros com `ux0:data/VSTEST/bench.txt` (ver [Rodar](#rodar)). Depois, três cenas cujos draws leem um uniform buffer em sequência, conferidas por pixel: o mesmo buffer duas vezes e outro duas vezes, o buffer reescrito entre dois draws de uma cena (os dois draws veem o último conteúdo, o hardware lê quando a cena roda), e a cena seguinte com o primeiro conteúdo de volta (`uniform_blocks_*`) |
| `results` | a tabela de resultados confere a si mesma, antes de tudo: cheia além do fim, ela tem de escrever a linha `results table_full FAIL` com a quantidade de itens que não couberam, contada na linha `# done`, para uma rodada nunca terminar como se todos tivessem sido gravados (`src/test_results.c`) |
| `display` | a fila de display do GXM, rodada primeiro, antes de o app inicializar o GXM (o caso inicializa e encerra o GXM sozinho, uma vez com `displayQueueMaxPendingCount` 1 e outra com 2): uma thread (prioridade 129, primeiro núcleo) adiciona 6 entradas o mais rápido que pode, e o callback segura a thread da fila de display por 2 vblanks. Como na libgxm 3.74, a entrada *i* só volta quando *i* - contagem callbacks já voltaram (`display_queue_<n>_pending_limit`: com 1 a chamada espera o callback anterior, com 2 uma entrada a mais espera na fila); com 1, uma thread de prioridade menor no mesmo núcleo roda enquanto a chamada espera e antes de ela voltar (`display_queue_1_other_thread_runs`: a espera é do gerenciador de threads); toda entrada é virada (`display_queue_<n>_frames_delivered`: 6 callbacks); os quadros seguem o ritmo do callback, 2 vblanks cada no contador de vblank (4 com contagem 1; o primeiro callback dela espera, em vez disso, a thread de prioridade menor ter rodado, então por mais que um host ocupado atrase quem chama, a entrada 2 ainda o encontra pendente), 29,97 fps a 59,94 Hz (14,98 com contagem 1) (`display_queue_<n>_vblanks_per_frame`, com o fps no valor: menos vblanks é FAIL, mais é SKIP, máquina ocupada) |

Não coberto (registrado como SKIP): texturas cube. Amostrar uma precisa de um fragment program com `samplerCUBE`, e
o jogo de teste só tem os programas pré-compilados do vita2d: o VitaSDK não tem compilador de shader, e os que existem
(o `psp2cgc` da Sony, o `libshacccg` do sistema) não podem ser redistribuídos, então nenhum programa de cube pode ir no
VPK. A amostragem de cube do renderizador é coberta pelos testes de renderizador da suíte. YUV pelo CSC1 também não
é checado: a conversão padrão dele (a libgxm 3.74 começa com BT.709 padrão) ainda é uma questão aberta do
renderizador. Um caminho com vitaGL ficou de fora: o caminho GXM direto já cobre o que o vitaGL desenharia, e o
compilador de shaders do vitaGL precisa de um módulo do sistema que o homebrew tem de extrair do console.

### Arquivo de resultados

`ux0:data/VSTEST/results.txt` é regravado depois de cada área. Uma linha por verificação, separada por tab:

```
área<TAB>verificação<TAB>OK|FAIL|SKIP<TAB>valor medido
```

Linhas começando com `#` são comentários; a segunda, `# firmware <versão> 0x<versão>`, diz o firmware que a rodada viu
(`sceKernelGetSystemSwVersion`), e uma rodada completa termina com `# done ok=N fail=N skip=N`. Toda linha
também vai para o log do sistema (`sceClibPrintf`) com o prefixo `VSTEST`, então o log de um emulador também as mostra.
O nome do usuário nunca é gravado (só o tamanho dele).

SKIP quer dizer que a verificação não pôde ser decidida sem o usuário (itens da entrada quando a janela é parada com
START+SELECT, valores de bateria que um console sem bateria informa como 0, `app0:` gravável quando instalado como
inseguro) ou é uma medida que depende do host (o fps da rodada automática do `perf`). As verificações de tempo
(`delay_*`, `wake_*`, `delay_round_4x1ms`, `mixer_round_deadline*`, `sema_wait_timeout`) se dividem em duas: o
contrato do console (um delay ou um timeout nunca termina antes no tempo do guest, toda rodada do mixer roda) dá OK ou
FAIL, e o limite que depende da carga do host (quanto atrasa) só troca um OK por SKIP com o valor.

### Resultados gravados num PS Vita de verdade

As verificações decidem pelo contrato escrito neste app; uma rodada num console de verdade decide se esse contrato é o
do console. Como nos pspautotests do PPSSPP (cujos `.expected` vêm de um PSP de verdade), o `results.txt` que um PS
Vita de verdade grava é guardado como o resultado esperado, `expected/vita-<firmware>.txt`, e toda rodada do VitaSharp
é comparada com ele: uma divergência é um erro do emulador, ou uma suposição deste app que o console desmente (os
layouts de textura abaixo, a cobertura do MSAA, códigos de erro, valores padrão), achada sem nenhum jogo.

Para gravar (uma vez por firmware, por quem tem um PS Vita com homebrew liberado):

1. Instale o VPK (artefato `testgame-vpk` do CI, ou `./build.sh`) por um gerenciador de arquivos e abra o *VitaSharp Test*. Não crie
   `ux0:data/VSTEST/kplugin_expect.txt` (a área `kplugin` fica SKIP).
2. Quando a janela de entrada abrir, aperte todos os botões, mexa os dois analógicos, toque os dois painéis e incline o
   console; nos diálogos, confirme (X / OK) e digite `VitaSharp` no teclado.
3. Quando a tela mostrar o menu, copie `ux0:data/VSTEST/results.txt` para o PC (FTP ou USB do gerenciador de arquivos). O arquivo
   só tem resultados e a versão do firmware: nada do nome do usuário (só o tamanho), da conta ou de número de série.
4. `build/testgame-compare.sh --record <esse results.txt> tests/VitaSharp.TestGame/expected/vita-<firmware>.txt`
   (Windows: `build/testgame-compare.ps1 -Record ...`) grava a gravação. Os valores que dependem do momento, do host
   ou das configurações e da entrada do console ([`expected/volatile.txt`](expected/volatile.txt)) viram `<*>`; os IDs
   de objetos do kernel num valor viram `<uid>`, e o resto do valor continua comparado.

Comparar: `build/testgame-run.sh` / `.ps1` compara toda rodada com cada `expected/vita-*.txt` (`compare.txt` na pasta
de saída) e falha numa divergência; à mão, `build/testgame-compare.sh <results.txt> <gravação>`. Uma linha é
comparada quando os dois lados a têm: o status quando os dois são OK ou FAIL (SKIP de qualquer lado não é comparado,
como um SKIP de tempo que depende do host no VitaSharp), e o valor também, a não ser que a gravação tenha `<*>`. Uma
verificação gravada no console que falta na rodada é divergência; uma verificação mais nova que a gravação só é
contada (grave de novo para cobri-la). Sem nenhuma gravação a rodada diz isso e só as verificações decidem, como
antes. Depois de uma divergência que é variação real do console (não erro do emulador), o valor da linha vira `<*>`
na gravação (ou uma regra no `volatile.txt`), com o motivo no commit.

### Convenções de layout que o teste assume

- Texturas swizzled: ordem de Morton com y no bit 0 e x no bit 1 (formatos comprimidos em blocos fazem o swizzle de
  blocos 4x4 inteiros).
- Texturas tiled: tiles de 32x32 texels guardados linha a linha, texels dentro do tile linha a linha.
- Texturas P4: o texel par no nibble de baixo.

Isso segue como o Vita3K decodifica esses formatos; uma rodada num console de verdade confirma ou desmente.

## Build

O build precisa do VitaSDK (`arm-vita-eabi-gcc`, `vita-elf-create`, `vita-make-fself`, `vita-mksfoex`,
`vita-pack-vpk`), `make`, `git`, `curl` e `bash`. Não precisa de CMake. A saída é `build/VitaSharpTest.vpk`.

### Linux

```sh
sudo apt install git curl make python3     # Debian / Ubuntu (Fedora: dnf, Arch: pacman)
./build.sh --install-sdk                   # primeira vez: instala o VitaSDK em ~/vitasdk com o bootstrap oficial do vdpm
./build.sh                                 # builds seguintes
```

### macOS

```sh
xcode-select --install                     # git, make, curl
./build.sh --install-sdk
./build.sh
```

### Windows (WSL)

O VitaSDK roda dentro do WSL 2 (Debian ou Ubuntu; `wsl --install -d Debian`). Dentro da distribuição:
`sudo apt install git curl make python3`. Depois, no PowerShell, nesta pasta (`tests/VitaSharp.TestGame`):

```powershell
.\build.ps1 -InstallSdk                    # primeira vez: instala o VitaSDK em ~/vitasdk dentro do WSL
.\build.ps1                                # builds seguintes (-Clean recompila tudo, -Distro escolhe outra distribuição)
```

O `build.ps1` roda o `build.sh` dentro do WSL. Defina `VITASDK` para usar um VitaSDK instalado em outro lugar.

## Rodar

- **PS Vita de verdade** (com homebrew liberado, em qualquer firmware que o suporte): copie
  `build/VitaSharpTest.vpk` para o console, instale por um gerenciador de arquivos e abra o *VitaSharp Test*. Resultados:
  `ux0:data/VSTEST/results.txt`.
- **VitaSharp**: `VitaSharp.Desktop run build/VitaSharpTest.vpk` instala e abre numa janela. Para uma rodada
  automática sem janela e sem mexer na sua pasta de dados:

  ```sh
  VitaSharp.Desktop run build/VitaSharpTest.vpk --reinstall --data=<pasta de teste> --vulkan --seconds=75 \
      --dialogs=auto --ime-text=VitaSharp --dump-frames=<pasta dos quadros> --dump-every=120 --log=<arquivo de log> \
      --input=cross@f120:10,circle@f135:10,square@f150:10,triangle@f165:10,up@f180:10,down@f195:10,left@f210:10,right@f225:10,ltrigger@f240:10,rtrigger@f255:10,start@f270:10,select@f285:10,lstick@f300:1:0:15,rstick@f320:0:-1:15,tap@f340:0.5:0.5:15,btap@f360:0.3:0.6:15,tilt@f380:40:20:60
  ```

  O `--vulkan` é necessário sem janela (sem renderizador nada é desenhado e as verificações com leitura de pixels
  falham). O arquivo de resultados fica em `<pasta de teste>/fs/ux0/data/VSTEST/results.txt` e o log tem todas as
  linhas `VSTEST`. A janela de entrada abre poucos quadros depois dos diálogos automáticos (o log diz em que quadro:
  `VSTEST input window opens at frame N`), então os passos acima, contados em quadros apresentados, caem dentro dela.
  O firmware é opcional: com as pastas `os0`, `vs0` e `sa0` de um firmware instalado na pasta de teste (junctions
  ou cópias) a rodada é a mesma.
- **Sair depois da rodada**: com um arquivo `ux0:data/VSTEST/exit_after_run` (qualquer conteúdo; no VitaSharp
  `<pasta de teste>/fs/ux0/data/VSTEST/exit_after_run`) o app chama `sceKernelExitProcess(0)` logo depois da rodada
  automática, como o "Sair" de um jogo. Um Vita de verdade volta ao LiveArea; o VitaSharp sem o shell encerra a
  sessão: a janela fecha, uma rodada headless termina bem antes do `--seconds` e o log tem `VSTEST exit after the
  run` seguido de `the game exited (0x0)`. Uma rodada que segue até o `--seconds` é a regressão.
- **Rodada conferida** (a que o job test-game do CI roda no Windows, no Linux e no macOS): `build/testgame-run.sh` /
  `build/testgame-run.ps1 <executável ou .dll do VitaSharp.Desktop> build/VitaSharpTest.vpk <pasta de saída>` faz a
  rodada automática acima (pasta de dados de teste, `exit_after_run`, `--vulkan`, os passos da entrada) e falha quando
  uma linha é FAIL, a rodada não chega ao `# done` ou diverge de uma gravação feita num PS Vita de verdade
  ([acima](#resultados-gravados-num-ps-vita-de-verdade); um quinto argumento opcional escolhe outra pasta de gravações).
- **Pelo core libretro, com o "Gravar tudo" desligado e ligado**: `build/testgame-core-capture.sh` /
  `build/testgame-core-capture.ps1 build/VitaSharpTest.vpk [pasta de saída]` roda o teste da suíte
  `LibretroCoreTests.TheTestGameHasTheSameResultsWithTheCaptureOnAndOff` (Category=Slow; pulado sem
  `VITASHARP_TESTGAME_VPK`, que os scripts definem): o core instala o VPK e faz a rodada automática duas vezes em
  pastas de dados de teste, uma sem a captura e outra com a opção do core "Gravar tudo" ligada do início ao `# done`, e o
  `build/testgame-compare.sh` compara o segundo `results.txt` com o primeiro como com uma gravação (os valores de
  [`expected/volatile.txt`](expected/volatile.txt) não são comparados, nem as verificações que ele marca como
  `measured time`: o atraso de uma espera depende da carga do host em quaisquer duas rodadas). A captura só observa: qualquer divergência é
  regressão da captura. Os mesmos scripts rodam `LibretroCoreTests.TheTestGameCaptureSaysHowFarEachFileWasRead`: só a
  área `files` (`only_areas`) com a captura ligada, e o `io_failures.txt` dela tem de listar o arquivo de que o jogo leu
  4 KB como `opened 2, read 4096 of 65536, ... not read to the end` e o lido inteiro como `read 65536 of 65536`, sem
  linha `window: boot picture` no `context.txt` nem achado `boot-picture` (o jogo apresenta os quadros logo). Mesmos
  requisitos da rodada conferida, mais o bash.
- **Bancada da thread de desenho** (sem jogo, sem celular): `build/testgame-bench.sh` / `build/testgame-bench.ps1
  --a=<executável ou .dll do VitaSharp.Desktop> --vpk=build/VitaSharpTest.vpk [--b=<outro build> | --env-b=K=V]
  [--runs=3] [--frames=600] [--phone-log=<last.log de um celular>]` roda só a área `bench` (`only_areas`), com o
  `bench.txt` pedindo os quadros, sob `--phone-profile` (dois núcleos do host, `VITASHARP_PHONE_AFFINITY`), e imprime o
  quadro da thread do guest (código gerado x chamadas HLE x esperas, ciclos do guest, ns por ciclo), chamadas HLE por
  quadro e as funções do topo, KB de uniformes por quadro e o GC, como medianas das rodadas; com `--b`/`--env-b` os dois
  lados se alternam e a tabela tem B - A, com `--phone-log` a razão celular / PC. Um quadro em 16 é apresentado: os
  outros desenham fora da tela e nunca esperam, então o tempo da thread é o custo dela (`--present=1`: todo quadro,
  no ritmo do display). [docs/notes/testgame-bench.md](../../docs/notes/testgame-bench.md) tem a calibração contra o
  celular.

## Plugins

A área `kplugin` testa a carga de plugins de um sistema com os módulos do próprio jogo de teste, compilados junto
com o app e empacotados no VPK (`app0:plugins/`). Tudo é código VitaSDK desta pasta (`plugins/`); nenhum módulo de
terceiros é usado.

| Arquivo | Tipo | O que faz |
| --- | --- | --- |
| `testkmod.skprx` | módulo de kernel | guarda o registro do boot (o module_start dele, um bloco de memória de kernel, uma thread iniciada com dois argumentos, uma thread residente, o module_start dos módulos depois dele); exporta `VsTestKmod` (syscalls que o app e os plugins de usuário chamam) e `VsTestKmodForKernel` |
| `testkorder.skprx` | módulo de kernel | o último do `*KERNEL`: registra o início, põe um gancho no export `vstk_kadd` do `testkmod` e no import de `strnlen` do `testkmod` (chamadas do framework de plugins) |
| `testkfail.skprx` | módulo de kernel | registra o início e retorna `SCE_KERNEL_START_FAILED`: tem que ser descarregado |
| `testknores.skprx` | módulo de kernel | registra o início e retorna `SCE_KERNEL_START_NO_RESIDENT`: tem que ser descarregado |
| `testkorphan.skprx` | módulo de kernel | importa uma biblioteca que nenhum módulo exporta: nunca pode iniciar |
| `testkcorrupt.skprx` | não é módulo | um arquivo de texto que a configuração cita: tem que ser pulado |
| `testumod_all.suprx` | plugin de usuário, `*ALL` | exporta `VsTestUmodAll`; registra o início por uma syscall |
| `testumod.suprx` | plugin de usuário, `*VSTEST001` | chama o `testkmod` no module_start, busca o módulo principal, põe um gancho no import de `sceClibStrnlen` do módulo principal e no export do `testumod_all`; exporta `VsTestUmod` |
| `testumod_other.suprx` | plugin de usuário, `*NPXS19999` | plugin de outro título: nunca pode estar no jogo de teste |

A configuração (escrita por `plugins/setup_plugins.sh` ou `.ps1`) lista, no `*KERNEL`, `testkmod`, um módulo
ausente, `testkcorrupt`, `testkorphan`, `testkfail`, `testknores` e `testkorder`. O app importa as bibliotecas dos
plugins como fracas (weak), então inicia sem elas, e lê o que esperar de `ux0:data/VSTEST/kplugin_expect.txt`:
`on ur0`, `on ux0` (carregados dessa configuração) ou `off` (nada carregado); sem o arquivo a área é SKIP.

```sh
plugins/setup_plugins.sh <pasta de teste> ur0 on     # ur0:tai/config.txt, plugins esperados carregados
plugins/setup_plugins.sh <pasta de teste> ux0 on     # ux0:tai/config.txt
plugins/setup_plugins.sh <pasta de teste> both on    # as duas: vale a do ux0:tai
plugins/setup_plugins.sh <pasta de teste> ux0 off    # uma configuração, plugins esperados não carregados
echo kplugin > <pasta de teste>/fs/ux0/data/VSTEST/only_areas     # opcional: roda só esta área
VitaSharp.Desktop run build/VitaSharpTest.vpk --reinstall --data=<pasta de teste> --seconds=30 --kernel-plugins=on     --log=<arquivo de log>
```

No VitaSharp os plugins só carregam com a opção "Ativar Plugins do Kernel" (`--kernel-plugins=on`); `off` é a
expectativa com a opção desligada. As duas combinações trocadas reprovam a área: plugins esperados com a opção
desligada reprovam todos os casos de "carregou", e a opção ligada com `off` esperado reprova todos os casos de "nada
carregou". Num PS Vita de verdade os módulos vão para `ur0:tai` (o `app0:plugins/` tem todos depois da instalação),
com a configuração escrita e um reboot: módulos de kernel só carregam no boot. O `config_source` lê o caminho do
módulo com o NID do FW 3.60 do `ksceKernelGetModuleInfo` (importado fraco), então no firmware 3.65 em diante ele
reprova lá.

As cinco configurações que cobrem a área, cada uma numa pasta de teste nova (argumentos do `setup_plugins` e a opção);
todas terminam com todos os casos `kplugin` OK:

| Configuração | `setup_plugins` | `--kernel-plugins` | O que confere |
| --- | --- | --- | --- |
| off, ur0 | `ur0 off` | `off` | o firmware puro: uma configuração e nada carregado |
| off, both | `both off` | `off` | o mesmo com as duas configurações |
| on, ur0 | `ur0 on` | `on` | todos os casos de carregado, lidos do `ur0:tai` |
| on, ux0 | `ux0 on` | `on` | o mesmo a partir do `ux0:tai` |
| on, both | `both on` | `on` | o `ux0:tai` vence o `ur0:tai` (`config_source`) |

Depois de cada rodada os arquivos de configuração continuam onde o `setup_plugins` os gravou, sem mudança: o
carregador de plugins só os lê.

- **Só algumas áreas**: com um arquivo `ux0:data/VSTEST/only_areas` (os nomes das áreas, ex.: `kplugin files`) a
  rodada automática roda só essas áreas.
  `TESTGAME_ONLY_AREAS` grava esse arquivo para o `build/testgame-run`, e `TESTGAME_RES_SCALE` dá à rodada uma resolução
  interna: `TESTGAME_ONLY_AREAS="exposure visibility" TESTGAME_RES_SCALE=0.75 build/testgame-run.sh ...`, como o CI faz.
  As verificações cujo valor exato depende dela (`global_*`, `mipmap_levels`) a leem de `ux0:data/VSTEST/res_scale`,
  gravado pelo mesmo script; sem o arquivo elas cobram os valores do console.

## Organização da pasta

```
src/                  o app (C11, VitaSDK)
  main.c              boot, rodada automática, menu
  app.c, app.h        controle, quadros de progresso, listas de resultado, laço dos diálogos, entradas dos testes
  gfx.c, gfx.h        renderizador sceGxm direto: tela, shader patcher, alvos fora da tela + leitura, retângulos, texto
  results.c, .h       tabela de resultados, linhas de log, results.txt
  test_*.c            um arquivo por área (graphics, input, audio, video, camera, files, dlc, threads, system, perf, bench, kplugin)
  savedata_dialog.h   declarações do sceSaveDataDialog (o VitaSDK tem os stubs, mas não o cabeçalho)
  shaders.S           embute os shaders pré-compilados
plugins/              o módulo de kernel e os plugins de usuário do jogo de teste ([Plugins](#plugins)): testkmod.c,
                      testkaux.c, testumod.c, um yml de exports por módulo, vstest_plugins.h (compartilhado com o
                      app), plugin_framework.h + plugin_stubs.yml (imports do framework de plugins), setup_plugins.sh / .ps1
stubs/firmware_stubs.yml  stubs de importação por NID das bibliotecas do firmware que o VitaSDK não tem (o
                      Makefile gera com o vita-libs-gen em build/stubs)
third_party/
  vita2d-shaders/     shaders GXP pré-compilados (+ fontes Cg) do libvita2d, MIT
  font8x8/            fonte bitmap 8x8, domínio público
expected/             resultados gravados num PS Vita de verdade (vita-<firmware>.txt) e volatile.txt, os valores
                      que uma gravação não compara
assets/icon0.png      ícone da LiveArea (gerado, 128x128 indexado)
assets/vstest.mp4     o filme da área video (make_movie.sh / make_movie.ps1, FFmpeg com libx264)
Makefile              regras de build (sem CMake)
build.sh, build.ps1   scripts de build (Linux / macOS; Windows pelo WSL)
```

## Dependências e licenças

| Dependência | Usada para | Licença |
| --- | --- | --- |
| Toolchain do [VitaSDK](https://github.com/vitasdk), newlib e bibliotecas de stubs | compilador, biblioteca C, stubs das chamadas do sistema, ferramentas de empacotamento | MIT / GPL (ferramentas) / licenças da newlib, como cada pacote do VitaSDK informa; nada disso é copiado para este repositório |
| Shaders do [libvita2d](https://github.com/xerpi/libvita2d) (`third_party/vita2d-shaders`) | os quatro pares de shaders GXP pré-compilados (clear, cor, textura, textura com tinta) | MIT (`third_party/vita2d-shaders/LICENSE`) |
| [font8x8](https://github.com/dhepper/font8x8) (`third_party/font8x8`) | o texto na tela | domínio público |

Os binários dos shaders foram extraídos dos objetos pré-compilados do libvita2d (`libvita2d/shader/compiled/*_gxp.o`);
as fontes Cg estão ao lado deles.

## Licença

Faz parte do repositório do VitaSharp, sob a licença dele (GNU GPL v3, veja o `LICENSE` na raiz do repositório).
Os arquivos de terceiros mantêm as próprias licenças listadas acima.
