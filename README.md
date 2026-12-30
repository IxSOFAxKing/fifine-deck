# Deck Tools for the Fifine D6 / StreamDock

One plugin for the Fifine (Mirabox StreamDock) software that adds press-and-hold buttons and a
Windows 11-style popup.

| Button | Tap | Hold |
|---|---|---|
| **Sonar Volume** | One volume step | Keeps stepping until released |
| **Sonar Output / Mute** | Next output device for chosen channels | Mute / unmute those channels |
| **Sonar EQ Preset** | Next EQ preset on a channel | Previous preset |
| **Sonar Mic Mute** | Mute / unmute the Sonar mic (key shows state) | - |
| **Sonar Mode** | Switch Classic / Streamer | - |
| **Light Dimmer** | Brighter / dimmer step (or toggle) | Ramp until released, jump, or toggle |
| **Light Toggle** | On / off (key shows state) | - |
| **HA Entity** | Any Home Assistant service, live on/off icons | Optional second service, or "hold to confirm" |
| **HA Gauge** | Live value on the key (print progress, temperatures, any sensor) | - |
| **HA Media** | Play/pause, skip, volume (repeats), mute or power - your choice; shows now-playing artwork | A second action of your choice |
| **PC Monitor** | Opens Task Manager | - (shows live CPU / GPU / RAM usage, temps, VRAM, power with a graph) |
| **Display Brightness** | Brighter / dimmer step, jump to a level, or cycle levels - for one display, a group, or all | Ramp until released (or a second level / previous level) |
| **Game Library** | Opens a frosted overlay of all installed Steam and Xbox app games (mouse, keyboard or Xbox controller to pick) | - |
| **Deck Update** | Check for updates | Install the update |

## Install

In PowerShell:

```powershell
irm https://raw.githubusercontent.com/IxSOFAxKing/fifine-deck/main/install.ps1 | iex
```

This replaces the older separate *Sonar Deck* and *HA Deck* plugins (a backup is kept in
`%APPDATA%\HotSpot\StreamDock\plugin-backup-*`). Existing buttons keep working.

## Updates

Add a **Deck Update** key. It shows the installed version and lights up when a new release is
available. Hold it to install; the Fifine software closes, updates and reopens on its own.
Tick *Auto-install* in its settings to skip the hold.

## Home Assistant dashboard

If these helpers exist in Home Assistant, Deck Tools keeps them in step with the PC, both ways:

| Helper | Follows |
|---|---|
| `input_number.pc_sonar_game` / `chat` / `media` / `aux` / `mic` | Sonar volume |
| `input_boolean.pc_sonar_<channel>_mute` | Sonar mute |
| `input_number.pc_display_1`, `_2`, `_3`... | Brightness, displays numbered left to right (Twinkle Tray or software dimming; paused in Remote Desktop) |
| `input_text.pc_game`, `input_text.pc_game_art` | The running Steam or Xbox app game and its picture (PC to Home Assistant only) |

It uses the address and token already saved for the Home Assistant keys. When it connects, the PC's levels are sent to
Home Assistant first, so restarting Home Assistant never changes a volume or a screen.

## Popup look

`%APPDATA%\SonarOSD\backdrop.txt` (restart the Fifine software after changing it):

- `system` - Windows 11's own flyout material
- `blur <darkness> <blur>` - e.g. `blur 30 60` (both 0-100)
- `clear <darkness>` - see-through tint, no blur
- `acrylic <darkness>` - older frosted blur

## Releasing (for development)

Change the number in `VERSION` and push to `main`. GitHub Actions builds `AdamDeck.zip` and
publishes it as release `v<VERSION>`; every installed copy then sees the update on its Deck Update key.

## Sonar mixer (tray icon)

While the Fifine software is running, Deck Tools puts a speaker icon in the system tray. Click it for a
Windows 11 style flyout with a slider and mute button for every Sonar channel (Game, Chat, Media, Aux, Mic).
Drag or scroll to change a level, click a channel's icon to mute it, click anywhere else to close.
The gear opens the mixer's settings: pick which channels show, choose the tray icon (or use your own .png/.ico),
and open SteelSeries GG. Settings are saved in `%APPDATA%\SonarOSD\mixer.txt`.
The background follows the same `backdrop.txt` setting as the volume popup.

## Start order after a restart

Brightness keys (and the Home Assistant sync) work through Twinkle Tray. Deck Tools now notices when Twinkle Tray
starts or finds its monitors and looks at the displays again, so the order programs open in no longer matters.
To also have the Fifine software open only after Twinkle Tray, Deskmate and SteelSeries GG, run this once
in PowerShell with all of them open:

    irm https://raw.githubusercontent.com/IxSOFAxKing/fifine-deck/main/startup-order.ps1 | iex

Undo with `$DeckUndo = 1; irm https://raw.githubusercontent.com/IxSOFAxKing/fifine-deck/main/startup-order.ps1 | iex`.
What happened at the last sign-in is written to `%TEMP%\AdamDeckStartup.log`.

