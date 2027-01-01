<!-- pair: ar-cards.pt-BR.md sha256=0f840bdf3610b46c31de1e03a5bb5c764f8779a3d953dd2399fea9da54e59140 -->
# VR cards (Ambiente AR virtual)

**English** | [Português](ar-cards.pt-BR.md)

Some Vita games use the rear camera to look at printed AR cards on a table and draw things on top of them. On a PC or
a phone there is no Vita to point at a table, so VitaSharp can give the game a **virtual table** instead: the Vita's
rear camera shows a table with your cards, seen from a virtual Vita that you move, and the Vita's motion sensors
(accelerometer and gyroscope) follow that same virtual Vita, so the picture and the sensors always agree.

## Off by default

The option is called **Enable VR cards** (*Ativar cartas VR*) and it is **off by default**, on the desktop and on
Android, globally and per game. While it is off nothing changes in any game: the cameras and the motion sensors keep
their own settings, exactly as before. Turn it on only for the games that use AR cards.

| Where | Desktop | Android |
| --- | --- | --- |
| Every game | **Settings > Emulation > Enable VR cards** (next to the back camera) | **Settings > Cameras > Enable VR cards** |
| One game | the game's page > **Enable VR cards** (default / on / off); or, while playing, `Tab` > **Enable VR cards in this game** (applies at once, saved as the game's choice) | the game's page > **Enable VR cards** (on / off; the game's choice wins over Settings, **Back to the Settings defaults** goes back to Settings) |
| Command line | `--ar-cards=on` | - |

On Android, with the option on (in Settings or only for that game), the game screen gets a **cards button** (the card
chip right of the pause chip, hidden and shown with it). The VR mode starts on; the button turns it off and on at
once, without restarting the game (dimmed = off: the game sees the phone's own camera and sensors again). While it
is on, turning the phone turns the virtual Vita (the phone's gyroscope, as a controller's gyroscope on the desktop).
With the option off there is no button and nothing changes. A Record everything (F8) capture says which state it was
in (`ar cards:` line of its report).

## Your cards: the card folder

Games recognise **only their own cards**. VitaSharp does not include them: you supply a picture of each card (a scan,
a photo or an image you exported from the cards you printed). Put them in the **`ar-cards`** folder inside your
[data folder](../README.md#where-your-data-lives), named by the card's number: `1.png`, `2.png` ... `6.png` (`.jpg` and
`.jpeg` work too).

| System | Card folder |
| --- | --- |
| Windows | `%APPDATA%\VitaSharp\ar-cards` |
| Linux | `~/.local/share/VitaSharp/ar-cards` |
| macOS | `~/Library/Application Support/VitaSharp/ar-cards` |
| Android | `/sdcard/.vitasharp/ar-cards` (without "All files access": `Android/data/io.github.vitasharp/files/ar-cards`) |

The folder is created (empty) when you turn the option on; **Settings > Emulation > VR card folder > Open card folder**
opens it. A card without a picture shows a generic marker (`01` ... `06`, a black frame with the number), which is
only there for tests: games do not recognise it. Crop each picture to the card's face, upright (the card's top edge at
the top of the picture). The card on the virtual table keeps the picture's proportions, never stretched: its shorter
side is 8 cm. A picture of the whole card (taller than wide, the square marker above the number) is a portrait card;
a square picture of the marker alone is an 8 cm square. The log says when a picture is not square, with the size the
card gets on the table.

You can also put the PDF of the cards you printed in the folder (for example `cards.pdf`): VitaSharp takes the
JPEG images inside it, in the order they are in the file, as the cards 1, 2, ... 6; a loose picture (`1.png`...) wins
over the PDF for its card. A PDF whose cards are drawn as vectors, or whose images are not JPEG (Flate, JPEG 2000), gives
no card: the panel and the log say so, and then you save each card as an image.

## Moving the virtual Vita

The controls work only while the option is on; off, every key, button and the mouse do what they did before. The
new ones (closer, farther, hold the card, right stick moves the Vita) are remappable in **Settings > Controls**, in the
**VR cards (new)** group; the tilt, twist and re-centre keys are the ones of the motion group there.

| Control | What it does |
| --- | --- |
| Middle mouse button + drag | Turns (left/right) and tilts (up/down) the Vita around the point it looks at |
| `Shift` + middle button + drag | Walks over the table |
| Mouse wheel, `PageUp` / `PageDown` | Closer / farther |
| `T` / `G` / `F` / `H` (keypad `8` `5` `4` `6`) | Tilt forward / back / left / right |
| `Shift` + `T` / `G` / `F` / `H` | Walk forward / back / left / right over the table |
| `R` / `Y` (keypad `7` `9`) | Turn left / right |
| `B`, keypad `2` or the `2` key | Re-centre: back to "holding the Vita over the table" |
| `M` held with the mouse over a card | Drags that card on the table (release `M` to drop it) |
| Controller `R3` | Switches the right stick between the game and the Vita (while it moves the Vita, the game reads it centred) |
| Right stick (after `R3`) | Turns and tilts; with `L2` held it walks, with `R2` held it moves closer / farther |
| Controller gyroscope | With **Use the controller's gyroscope** on (Settings > Controls), turning the controller turns the Vita |

`Shift` is the left one; the right `Shift` counts too only while your keyboard mapping binds it to nothing (the default
mapping makes it Select). While `R3` has given the right stick to the Vita, the game gets neither that stick nor
`L2` / `R2` (which the default controller mapping makes L/R); `R3` again gives them back.

A keyboard mapping saved before these keys existed gets each of them that it does not use yet, also on a control that
already has other keys (only the keypad on "tilt left" gets `F` too). A key your mapping uses for something else stays
there: the panel says which ones ("Keys used by other controls: T") and the log has one line each
(`Input: default key T (TiltForward) is bound to TouchFront ...`); change them in **Settings > Controls** if you want.
With the option on, a key bound both to a VR cards control (zoom, hold the card, the panel) and to a Vita button does
only the cards control: holding `M` on a mapping that also makes `M` the PS button drags the card and the game does not
see PS (the log says it: `Input: key M is bound to ArGrabCard and to PS ...`). With the option off the key does what
the mapping says.

The mouse points at the game's screen as you see it: the game shows the 4:3 camera picture over the whole 960 x 544
screen, its top and bottom cut, and `M` takes the card under the pointer also near the edges.

## The Ambiente AR virtual panel

`Tab` (remappable: **Settings > Controls > VR cards (new)**) opens and closes a panel on the right of the game window,
with the option on or off; the game keeps running behind it and shows through the panel (85% opaque), and clicks on
the panel never reach the game (with **Clicks and touches only for the game** on, a click on an empty spot of the
panel, away from its switches, buttons and cards, touches the game under it).

| Part of the panel | What it does |
| --- | --- |
| Enable VR cards in this game | Turns the option on or off now, without restarting the game: on, the back camera shows the table and the motion sensors follow the virtual Vita; off, the back camera and the sensors are your own settings again. The choice is saved as the game's own (the game's page shows it) |
| Clicks and touches only for the game | On, every click (and touch) on the game's screen is a plain front touch, as with the option off, and no mouse gesture moves the virtual Vita or a card (middle button drag, wheel, `M` + pointer); the keys and the controller still move the Vita. Turn it on after placing the cards, off to drag them again. Off by default; saved as the game's own choice (`--ar-cards-touch-only=on`) |
| View from above | The table, its cards and the Vita (a dot where the lens is, a line to where it looks); the selected card has a blue outline. Drag a card to move it (it stays on the table) |
| `01` ... `06` | The box puts the card on the table or takes it off; a click on the number selects the card |
| All / None / Only selected | Which cards lie on the table |
| Turn 15° | Turns the selected card |
| Look at selected | The Vita moves over the selected card |
| Distance `-` / `+` | The Vita's distance to the point it looks at (2 cm a click) |
| Background | All dark, a plain room or **Webcam** ("My webcam behind") behind the table |

## The background

**Settings > Emulation > VR cards background** (or `--ar-cards-background=dark|room|webcam`) chooses what is behind the
table when a game starts; the panel changes it while you play. **My webcam behind** shows your webcam's picture behind
the table and the cards (the webcam of **Back camera** in the same settings; when the game already uses it, the same
picture, the webcam is opened once). Without a webcam, or before it sends a picture, the background is grey and the
panel says so ("No webcam"); the log has the same notice. Dark is the default.

The picture is smoothed where it matters: 4 samples per pixel on the edges of the cards and of the table, and each
card read at the size it has on the screen (a large picture seen from afar is averaged, not skipped), so the markers'
edges are straight lines, not stairs.

## What a capture says

**Record everything** (`F8`) writes where the rear camera's picture comes from: the log has
`Camera: Back camera -> Ambiente AR virtual ...` with the background, the cards on the table (and whether each came
from your folder or is a generic marker) and the virtual Vita's pose, and `context.txt` has the same in its
`rear camera:` line. `camera_back_last.png` is the last frame the game read from the rear camera, exactly as it got it
(turned back into a picture from the game's own format), and `context.txt` says its frame number, the output format the game asked for (e.g. `format=5 (ABGR)`) and, for ARGB/ABGR,
the alpha bytes it got (`alpha 255..255`: the Vita writes 255 in every pixel) in the `rear camera last read:` line.
