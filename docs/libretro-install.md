<!-- pair: libretro-install.pt-BR.md sha256=8ac43358502de871f8bf48979db14b4ab7f04d7c345899f688ca7eee76b76647 -->
# PS Vita games in your libretro frontend

*[Português](libretro-install.pt-BR.md)*

For people who play in a libretro frontend. You do not need the VitaSharp app. The steps use RetroArch as the example; in another frontend,
the files go to its folders for the same things.

> [!NOTE]
> Download `vitasharp-libretro.zip` from the [Releases page](https://github.com/guilhermerochas/VitaSharp/releases): the core and the installer are in it.
> They include no games, firmware or Sony code. Use games and licenses of your own.

## 1. Copy the core

Close RetroArch and copy to its folder (**Settings > Directory** shows where each one is):

| What | Where |
|---|---|
| From the zip's folder `core`, the `.dll` (Windows), `.so` (Linux) or `.dylib` (macOS) files, and the folder `ffmpeg` (Windows and Linux) | `cores` |
| `vitasharp_libretro.info` | `info` |
| `PSVUPDAT.PUP` and `PSP2UPDAT.PUP`, the official firmware and fonts ([where to get both](../README.md#firmware-and-system-fonts)) | `system` |

The firmware is optional and many games start without it. It is installed the first time you open a game.

## 2. Install your games

A PS Vita game has to be unpacked with its license before it opens. The program **VitaSharp for libretro** (`VitaSharp.LibretroSetup`) does
that:

1. Choose the **Games folder**: where the games go. It is remembered.
2. Click **Install games** and pick one or more `.pkg`, `.vpk` or `.zip` files, or drag them onto the window.
3. For each `.pkg` you are asked for its license: choose your `work.bin` or `.rif`, or paste the zRIF.

**Delete the original file after installing** deletes the package once the game is complete, and no other file. Install updates and add-ons in the
same way, into the same folder.

## 3. Play

1. In RetroArch: **Load Core**, then **Sony - PlayStation Vita (VitaSharp)**.
2. **Load Content**, then the game's `eboot.bin`. The installer says where it is, and **Open the game's folder** takes you there.

The first start of a game is slower.

### Touch with the mouse

Click where you would touch. In full screen RetroArch hides the mouse pointer, so the game's picture shows one while you move the
mouse (to turn it off: **Quick Menu > Core Options > Mouse pointer over the picture in full screen**). The right mouse button
touches the rear panel.

Some games have menus that take only touch, as on the console. In the main menu of Uncharted: Golden Abyss, drag the item to the middle
and click it there.

### Touch with the controller

With a DualShock 4 or DualSense, the controller's touchpad is the Vita's screen. Hold **L2** to touch the rear panel, or **R2** to touch
both. To turn it off: **Quick Menu > Core Options > Controller's touchpad as the Vita's screen**.

- **Windows:** connect the controller with the USB cable. Over Bluetooth it usually does not send the touchpad.
- **Linux:** your user needs permission to read the controller. If the touchpad does nothing, make the file
  `/etc/udev/rules.d/70-vitasharp-touchpad.rules` with this line, then connect the controller again:
  `KERNEL=="hidraw*", KERNELS=="*:054C:*", MODE="0660", TAG+="uaccess"`
- A program that makes the controller look like an Xbox one can hide the touchpad.

### More than one controller

Some games take up to four players on a PS TV. With the game open, go to **Quick Menu > Core Options**, set **Console** to
**PlayStation TV**, close the game and open it again. Each player joins by pressing a button. A player leaves when **Device Type** of that
port is set to **None** (**Quick Menu > Controls**).

With **PlayStation TV**, L2, R2, L3 and R3 are the game's too. They do nothing in a game that has no use for them.

### Games you play by tilting the console

If your controller has motion sensors that RetroArch can read, tilt the controller. If not, use the numeric keypad with **Num Lock**
on: **8** and **5** tilt forward and back, **4** and **6** to the sides, **7** and **9** twist. You can also hold the middle mouse
button and move the mouse; **2** undoes what the mouse turned.

### A sharper picture

In **Quick Menu > Core Options**, set **Internal resolution** to **2x**, **3x** or **4x**. It changes at once, also with the game
open. It takes a faster graphics card; **1x** is the Vita's own resolution.

### Aiming with the mouse

In **Quick Menu > Core Options**, set **Mouse as a stick** to **Right stick** (the camera in most games) or **Left stick**. Press **F11** to keep
the cursor inside the window. The left button still touches the screen.

## You already have VitaSharp?

Open the `eboot.bin` of a game installed in the VitaSharp app. To use its firmware and saves too, make a text file named `data-root.txt` in
the folder `VitaSharp` of RetroArch's `system` folder. Its only line is VitaSharp's data folder (in the VitaSharp app: **Settings > Advanced >
Data folder**). RetroArch's list then follows the games you install or remove in the app. To turn that off: **Settings > Advanced > Game list of
your libretro frontend**.

Do not run the same game in both at the same time.

## Where your saves are

In RetroArch's `saves` folder: `VitaSharp/savedata`, one folder per game. Copy that folder to keep a backup. Saves made with an
earlier version are copied there when you open the game. With `data-root.txt`, they are in VitaSharp's own data folder.

## What does not work yet

- RetroArch's rewind, run-ahead and netplay: each save state stops the game for longer than a frame, so RetroArch does
  not offer them with this core. Save states (**Save State** and **Load State**) work, except while a text or message
  box of the game is open.
- PSP, PSone and PlayStation Mobile titles.

## Record everything (the desktop's F8)

The same capture as F8 on the desktop app (log, frames, input, GPU, a save state), for a developer to find the bug without the
game. RetroArch's **F8** is its own screenshot, so in the core:

- Press **F12** while playing to start, play until the problem shows, and press **F12** again to stop. It stops by itself after
  60 seconds.
- Or, without a keyboard (a controller, Android): **Quick Menu > Core Options > Record everything (F12)**: **On** starts, **Off**
  stops and saves. After 60 seconds it stops by itself and goes back to **Off**. F12 changes the option too.
- **Pre-recording** in the same menu, **On**, also keeps the 10 seconds before you start (for problems that come and go at once).

RetroArch's screen says when the recording starts and where it was saved: the `captures` folder inside `VitaSharp` in RetroArch's
`system` folder (or in the data folder you chose with `data-root.txt`), one zip per recording, the same on Windows, Linux, macOS and
Android. The zip has no game files, licenses or user name.

The core's log, `vitasharp.log` next to it, is written while you play. Windows Explorer may show the date of the previous session
until RetroArch is closed; the lines inside are current.

## Something went wrong?

- **The installer failed:** the file `libretro-setup.log`, in your games folder, has the details.
- **A button or a click does nothing in the game:** press it a few times and look in `vitasharp.log` (RetroArch's `system` folder,
  inside `VitaSharp`) for the lines with `libretro: input:`. If the button is there, RetroArch passed it on, and the game may have no use for it.
- **A game freezes, flickers, slows down or shows something wrong:** record it with **Record everything** (below) and send the
  zip it leaves.
- **Anything else:** [report it](../README.md#report-a-bug) with the file `vitasharp.log`, which is in
  RetroArch's `system` folder, inside `VitaSharp`, and `libretro-setup.log`. They have neither your user name nor your licenses.
