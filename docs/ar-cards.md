<!-- pair: ar-cards.pt-BR.md sha256=bf3d006d9293e1002345c42ea257f551c09237e8f4da39a6e47cefa68bcdbdaa -->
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
| Every game | **Settings > Emulation > Enable VR cards** (next to the back camera) | **Settings > Emulation > Enable VR cards** (coming with the app's next update; the setting is already shared and off) |
| One game | the game's page > **Enable VR cards** (default / on / off) | the game's settings (coming with the app's next update) |
| Command line | `--ar-cards=on` | - |

On Android, with the option on, an on-screen button turns the VR mode on while you play (coming with the app's
update).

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
the top of the picture). PDFs are not read yet: export each card as an image.

## Moving the virtual Vita

| Control | What it does |
| --- | --- |
| `B`, keypad `5` or the `5` key | Re-centre: back to "holding the Vita over the table" |

More controls (mouse, keyboard, controller, the window that shows the table from outside, the room and webcam
backgrounds) come in the next updates of this feature; the plan is in the roadmap.

## What a capture says

**Record everything** (`F8`) writes where the rear camera's picture comes from: the log has
`Camera: Back camera -> Ambiente AR virtual ...` with the background, the cards on the table (and whether each came
from your folder or is a generic marker) and the virtual Vita's pose, and `context.txt` has the same in its
`rear camera:` line.
