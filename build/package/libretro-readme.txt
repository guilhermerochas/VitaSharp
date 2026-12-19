VITASHARP PARA LIBRETRO  (English below)

Jogos de PS Vita no RetroArch ou em outro frontend de libretro, sem o VitaSharp completo.
Não vêm jogos nem firmware: use os seus.

1. Feche o RetroArch.
2. Da pasta "core", copie para a pasta "cores" do RetroArch os arquivos do seu sistema:
   - Windows: os arquivos .dll e a pasta ffmpeg
   - Linux:   os arquivos .so e a pasta ffmpeg
   - macOS:   os arquivos .dylib
   O arquivo FFmpeg do seu sistema (FFmpeg-Windows.txt, por exemplo) diz para que a pasta ffmpeg serve nele.
3. Copie o arquivo vitasharp_libretro.info para a pasta "info" do RetroArch.
4. Ponha o PSVUPDAT.PUP (o firmware oficial do PS Vita) na pasta "system" do RetroArch. O core o instala sozinho.
5. Abra o VitaSharp-Instalador do seu sistema e instale os seus jogos.
6. Abra o RetroArch, carregue o core VitaSharp e abra o eboot.bin do jogo.

Não achou as pastas? No RetroArch: Configurações > Diretório.
Windows: se aparecer um aviso, "Mais informações" > "Executar assim mesmo".
macOS: antes de tudo, rode no Terminal, na pasta em que você descompactou:
   xattr -dr com.apple.quarantine vitasharp-libretro
   brew install molten-vk vulkan-loader ffmpeg@8


VITASHARP FOR LIBRETRO

PS Vita games in RetroArch or another libretro frontend, without the full VitaSharp.
No games or firmware are included: use your own.

1. Close RetroArch.
2. From the folder "core", copy the files of your system to RetroArch's "cores" folder:
   - Windows: the .dll files and the folder ffmpeg
   - Linux:   the .so files and the folder ffmpeg
   - macOS:   the .dylib files
   Your system's FFmpeg file (FFmpeg-Windows.txt, for example) says what the folder ffmpeg is for in it.
3. Copy the file vitasharp_libretro.info to RetroArch's "info" folder.
4. Put PSVUPDAT.PUP (the official PS Vita firmware) in RetroArch's "system" folder. The core installs it by itself.
5. Open the VitaSharp-Instalador of your system and install your games.
6. Open RetroArch, load the VitaSharp core and open the game's eboot.bin.

Cannot find the folders? In RetroArch: Settings > Directory.
Windows: if a warning appears, "More info" > "Run anyway".
macOS: before anything else, run in the Terminal, in the folder where you unpacked it:
   xattr -dr com.apple.quarantine vitasharp-libretro
   brew install molten-vk vulkan-loader ffmpeg@8
