<!-- pair: libretro-install.pt-BR.md sha256=62db96e6c4d44a9b672541bd6d572750932d66bff2c5b19fba1d571706bc7e7e -->
# PS Vita games in RetroArch

*[Português](libretro-install.pt-BR.md)*

For people who play only in RetroArch. You do not need the VitaSharp app: the program **VitaSharp for libretro**
(`VitaSharp.LibretroSetup`) puts the core, your firmware and your games in place, and the games show up in RetroArch with their
pictures.

> [!NOTE]
> There is no ready download of this program yet: for now it has to be [built from the source](notes/libretro.md#the-installer).
> It includes no games, firmware or Sony code. Use games and licenses of your own.

## What you need

- RetroArch on Windows, Linux or macOS, opened at least once. **Close RetroArch** before you install something.
- A graphics card with Vulkan.
- Your games: a `.pkg` with its license (a `work.bin` or `.rif` file, or the zRIF text), or a `.vpk` or `.zip`.

## 1. Install the core

1. Open **VitaSharp for libretro**. The first line shows the RetroArch it found. If it is the wrong one or none, click
   **Choose folder** and pick the folder that has the file `retroarch.cfg`.
2. On the line **VitaSharp core**, click **Install**. If it asks for a folder, pick the one where the core's files are.

## 2. Install the firmware (optional, recommended)

Many games start without it. With it the games use the console's own libraries and fonts.

1. Download the system software from the PlayStation website. The file is `PSVUPDAT.PUP`.
2. On the line **Firmware**, click **Install** and pick it. Do the same with the font package, which is another
   `PSVUPDAT.PUP` ([where to get both](../README.md#firmware-and-system-fonts)).

## 3. Install your games

1. On the line **Games**, click **Install a game** and pick the file. You can also drag it onto the window.
2. A `.pkg` asks for its license: pick your `work.bin` or `.rif`, or paste the zRIF.
3. Wait for the message that the game is in RetroArch. If you cancel, the game does not go into the list.

## 4. Play

1. Open RetroArch and go to **Playlists**, then **Sony - PlayStation Vita**.
2. Choose the game and then **Run**.

The first start of a game is slower. The games of the list have their own icon as the picture. RetroArch's collection has
box art of very few PS Vita games; when it has yours, **Download Thumbnails** on the game gets it. A picture you put there
yourself stays.

### Touch with the mouse

Click where you would touch. In full screen RetroArch hides the mouse pointer, so the game's picture shows one while you move the
mouse (to turn it off: **Quick Menu > Core Options > Mouse pointer over the picture in full screen**). The right mouse button
touches the rear panel.

Some games have menus that take only touch, as on the console. In the main menu of Uncharted: Golden Abyss, drag the item to the middle
and click it there.

### More than one controller

Some games take up to four players on a PS TV. With the game open, go to **Quick Menu > Core Options**, set **Console** to
**pstv**, close the game and open it again. Each player joins by pressing a button. A player leaves when **Device Type** of that
port is set to **None** (**Quick Menu > Controls**).

With **pstv**, L2, R2, L3 and R3 are the game's too. They do nothing in a game that has no use for them.

### Games you play by tilting the console

If your controller has motion sensors that RetroArch can read, tilt the controller. If not, use the numeric keypad with **Num Lock**
on: **8** and **5** tilt forward and back, **4** and **6** to the sides, **7** and **9** twist. You can also hold the middle mouse
button and move the mouse; **2** undoes what the mouse turned.

### Aiming with the mouse

In **Quick Menu > Core Options**, set **Mouse as a stick** to **right** (the camera in most games) or **left**. Press **F11** to keep
the cursor inside the window. The left button still touches the screen.

## You already have VitaSharp?

RetroArch can use the same games, firmware and saves, with nothing copied:

1. In **VitaSharp for libretro**, install the core.
2. On the line **Installed VitaSharp**, click **Choose folder** and pick VitaSharp's data folder (in the VitaSharp app:
   **Settings > Advanced > Data folder**). All your games go into the list.

From then on there is nothing to run: when you install or remove a game in the VitaSharp app, RetroArch's list follows. To
turn that off: **Settings > Advanced > RetroArch game list**, in the VitaSharp app.

Do not run the same game in both at the same time.

## Where your saves are

In RetroArch's `saves` folder: `VitaSharp/savedata`, one folder per game. Copy that folder to keep a backup. Saves made with an
earlier version are copied there when you open the game. With `data-root.txt`, they are in VitaSharp's own data folder.

## What does not work yet

- RetroArch's rewind, run-ahead and netplay: each save state stops the game for longer than a frame, so RetroArch does
  not offer them with this core. Save states (**Save State** and **Load State**) work, except while a text or message
  box of the game is open.
- PSP, PSone and PlayStation Mobile titles.

## Something went wrong?

- **The game is not in the list:** close RetroArch and open it again. If you install games in the VitaSharp app, open the app
  once too.
- **RetroArch has no system folder:** in RetroArch, **Settings > Directory > System/BIOS**.
- **The list is in a format this program cannot change:** in RetroArch, **Settings > Playlists**, turn off **Save Playlists
  Using Old Format** and **Compress Playlists**.
- **A button or a click does nothing in the game:** press it a few times and look in `vitasharp.log` (RetroArch's `system` folder,
  inside `VitaSharp`) for the lines with `libretro: input:`. If the button is there, RetroArch passed it on, and the game may have no use for it.
- **Anything else:** [report it](../README.md#report-a-bug) with the files `vitasharp.log` and
  `libretro-setup.log`, which are in RetroArch's `system` folder, inside `VitaSharp`. They have neither your user name nor your
  licenses.
