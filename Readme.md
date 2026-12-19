# HTPC-AVR-sync

A lightweight Windows tray app that intercepts your HTPC's volume keys and forwards them directly to your home theater AVR over the network. It also keeps your AVR in sync with your TV's power state.

## Why?

When you use audio bit-streaming (Dolby TrueHD, DTS-HD, Atmos, etc.), Windows' own volume slider has no effect on the actual audio output. This means the volume keys on your keyboard or remote do nothing. HTPC-AVR-sync solves this by capturing those keys and sending the real commands to your AVR instead.

## Features

- **Volume control** — VolumeUp / VolumeDown / Mute keys are intercepted and sent to the AVR
- **Volume OSD** — a compact overlay appears in the top-right corner whenever volume changes, showing a level bar and number on a 0–100 scale, then fades out automatically
- **Headphone detection** — hotkeys automatically pause when you switch to headphones or any non-AVR output, and resume when you switch back
- **TV power sync** — polls your Samsung TV's REST API; when the TV turns on or off, the AVR follows automatically. A failed poll is never read as "off" - the last known state is held until three consecutive failures, so one slow answer from the TV cannot drop the AVR mid-viewing
- **Start with Windows** — optional autostart via a checkbox (no manual registry editing)
- **Mute sync** — mute state is queried from the AVR before each toggle, so it stays in sync even if you mute from the AVR's own remote
- **Keep audio device alive** — optional checkbox opens a silent background audio stream on the AVR endpoint, preventing Windows from power-gating the driver between playback sessions; exclusive-mode apps (bit-streaming players) are detected and the stream yields automatically, then re-opens when the app is done
- **PotPlayer pass-through sync** — optional checkbox (off by default): PotPlayer bit-streams to the AVR but decodes to PCM on headphones or any other output, so a Dolby/DTS bitstream never reaches a device that cannot decode it. See [PotPlayer pass-through sync](#potplayer-pass-through-sync)
- **Stereo desktop, surround games** — optional checkbox (off by default): the AVR output is 2-channel on the desktop, so the AVR's own upmixer (Dolby Surround, Neural:X) handles browsers, music and stereo videos, and switches to 7.1 (or Dolby Atmos for Home Theater) while a Steam game runs. See [Stereo desktop, surround games](#stereo-desktop-surround-games)
- **TV backlight (HyperHDR + WLED)** — optional checkbox (off by default): toggles local HyperHDR capture/LED output and a WLED LED strip from the tray menu, turns both off automatically when the TV powers off, and turns them on when PotPlayer starts while the TV is on after sunset. See [TV backlight (HyperHDR + WLED)](#tv-backlight-hyperhdr--wled)
- **Graceful error handling** — failed commands are logged in the UI; a tray alert only fires after 30 seconds of continuous failures

## Supported AVRs

- Denon
- Marantz
- StormAudio

Adding support for another AVR is straightforward — see [Adding a new AVR](#adding-a-new-avr) below.

## Supported TVs

- Samsung Smart TVs with network standby (REST API on port 8001)

## How To Use

1. Download the latest release and run `HTPC-AVR-sync.exe`
2. Select your AVR model from the dropdown and enter its IP address
3. Optionally enter your TV's IP address for power sync
4. Click **Save** while the AVR is the Windows default output — the app remembers that output as "the AVR", minimises to the tray and starts working immediately. If you click Save later while another output (e.g. headphones) is the default, the app asks before replacing the saved AVR output
5. Check **Start with Windows** if you want the app to launch automatically on boot

The volume log at the bottom of the window shows recent events (errors, TV state changes, audio device switches) when the window is open.

## PotPlayer pass-through sync

PotPlayer follows the Windows default output device, but its per-codec pass-through (bit-stream) switches are global. A bitstream the AVR decodes happily (AC3, E-AC3, TrueHD/Atmos ...) comes out of Bluetooth headphones as silence or loud clicking. Tick **PotPlayer: pass-through only on the AVR output** and the app keeps the two in step:

- **AVR is the default output** → the pass-through switches are restored
- **Any other output** (headphones, monitor speakers, an unknown device) → they are turned off and PotPlayer decodes to PCM, which every device can play

Things to know:

- It needs the AVR audio device to be saved (click **Save** while the AVR is the default output), the same as headphone detection.
- PotPlayer reads its settings when it starts and writes them back when it exits, so the app only changes them **while PotPlayer is closed**. If you switch output in the middle of a file, restart PotPlayer.
- The set of switches to restore is **learned**: whatever pass-through you have enabled in PotPlayer (Preferences → Audio → Pass-through) while the AVR is the default output is remembered. Change it there while on the AVR and the change sticks; a change made while on another output is overwritten.
- Nothing is polled. The app reacts to the default-output change it already tracks, to a change notification on PotPlayer's settings key, and to PotPlayer exiting.
- Un-ticking the option puts the learned switches back (once PotPlayer is closed) and then leaves PotPlayer alone.
- **LAV Audio too (v3.8):** codecs set to *System Default* in PotPlayer (Preferences → Filter Control → Audio Decoder) are decoded by the standalone LAV Audio Decoder, which bit-streams by its own switches (`HKCU\Software\LAV\Audio`, `Bitstreaming*`). The same checkbox keeps those in step the same way (learned profile in `HTPCAVRVolumeLAV.txt`). Useful because PotPlayer's built-in pass-through plays Blu-ray-style DD+ 7.1 (an AC-3 core plus an E-AC-3 dependent substream) at double speed; LAV packs it correctly, so set **EAC3** (and TrueHD) to *System Default*.
- Scope: the 64-bit PotPlayer with settings in the registry (`HKCU\Software\DAUM\PotPlayerMini64\Settings`, values with `Spdif` in the name). The 32-bit build and INI-file (portable) setups are not handled. The learned state is kept in `HTPCAVRVolumePotPlayer.txt` next to the exe.

## Stereo desktop, surround games

An AVR can only upmix what arrives as 2-channel. If Windows is set to 7.1 (or Dolby Atmos for Home Theater), every browser or music app reaches the AVR as a multichannel stream with only the front pair filled, so the AVR plays it from the fronts and its upmixer never engages. Set Windows to stereo and games are mixed down to stereo instead. Tick **Stereo desktop, surround while a Steam game runs** and the app switches the AVR output's format for you (the same setting as Sound settings → your AVR → Output → Format):

- **No game running** → 2-channel PCM, 16-bit 48 kHz. Set the AVR's sound mode for 2-channel input to its upmixer once; it remembers the mode per input.
- **A Steam game running and the AVR is the default output** → 7.1 PCM (16-bit 48 kHz). Edit `HTPCAVRVolumeGameAudio.txt` next to the exe to `GameFormat=atmos` for Dolby Atmos for Home Theater instead (needs Dolby Access set up for your AVR).
- **Headphones or any other output** are never touched. A game played on headphones leaves the AVR output at 2-channel.
- "A game is running" means Steam's `HKCU\Software\Valve\Steam` `RunningAppID` is non-zero while Steam runs. Nothing is polled: the app reacts to a change notification on that key and to the default-output change it already tracks.
- The format is only written when the wanted format changes (a game starts or exits, the AVR becomes or stops being the default output), so a format you pick by hand stays until the next such change. If the endpoint refuses the change (e.g. a player holds it in exclusive mode), the app retries a few times.
- Games read the output format when they start their audio, and the switch happens as Steam launches the game, so the game normally starts in 7.1. On a Denon AVC-X3800H the AVR re-locks to the new format in under a second.
- **Manual override for everything else** (non-Steam games, a film whose multichannel track the player decodes to PCM): right-click the tray icon → **Surround now (non-Steam game, DTS film)**. While ticked, the AVR output stays in the game format whenever the AVR is the default output. It is not saved, and it clears itself when the TV turns off, so the desktop is back to 2-channel the next time.
- Un-ticking the option leaves the format as it is.

## TV backlight (HyperHDR + WLED)

Optional ambient backlight control for an HTPC running [HyperHDR](https://github.com/awawa-dev/HyperHDR) with a [WLED](https://kno.wled.ge/) LED strip behind the TV. Everything runs locally on the HTPC with no external hub or cloud dependency.

### Setup

1. Install and configure HyperHDR on the HTPC (default local JSON-RPC endpoint `http://127.0.0.1:8090`, no local auth required for `componentstate`) and point it at your WLED controller.
2. Open HTPC-AVR-sync, tick **TV backlight (HyperHDR + WLED)**, enter your WLED controller's IP address in **WLED IP**, and click **Save**.
3. Hover over the checkbox or IP field for a quick in-app summary.

### Behaviour

All three triggers use the same on/off path: turning **off** disables HyperHDR's `LEDDEVICE` and `SYSTEMGRABBER` components (stopping desktop capture and UDP frames) and then sends `on: false` to WLED; turning **on** powers WLED on (clearing any live override) and enables HyperHDR's `ALL`, `SYSTEMGRABBER`, and `LEDDEVICE` components.

- **Manual toggle** — right-click the tray icon → **TV Backlight** (or click **Lights On/Off** in the main window). The tray item shows a checkmark while on.
- **TV turns off** — turns HyperHDR and WLED off automatically (requires **TV IP** to be configured).
- **PotPlayer starts after sunset** — when `PotPlayerMini64` launches while the TV is on and it is dark, the backlight turns on automatically and stays on until you turn it off manually or the TV powers off.

### Optional config overrides (`HTPCAVRVolumeConfig.txt`)

Out of the box, dark hours default to **18:30–07:00** local time. You can refine the behaviour by adding any of these optional lines to `HTPCAVRVolumeConfig.txt` (preserved across **Save**):

| Key | Default | Description |
|---|---|---|
| `BacklightLocation` | *(none)* | `latitude,longitude` in decimal degrees (e.g. `41.15,-8.63`). When set with `BacklightSchedule=sunset`, dark hours are computed offline from real solar elevation (sunset to sunrise, auto-adjusting across seasons). |
| `BacklightSchedule` | `sunset` | `sunset` (real sunset→sunrise if `BacklightLocation` is set, otherwise `18:30-07:00`), a custom fixed window `HH:mm-HH:mm` (e.g. `19:00-06:30`), or `always`. |
| `HyperHDRUrl` | `http://127.0.0.1:8090` | Local HyperHDR web/JSON-RPC base URL if you changed HyperHDR's port. |
| `BacklightProcess` | `PotPlayerMini64` | Process name (without `.exe`) that triggers auto-on after sunset (e.g. `mpc-hc64` or `mpv`). |

## Adding a new AVR

1. Create `AVRDevices/<Name>Device.cs` implementing `IAVRDevice`
2. Add a `case "<Name>":` block in `LoadDevice()` in `HTPCAVRVolume.cs`
3. Add `"<Name>"` to `cmbDevice.Items` in `HTPCAVRVolume.Designer.cs`
4. Register the new file in `HTPCAVRVolume.csproj`

## Building from source

Requires Visual Studio 2019+ or the .NET Framework 4.7.2 SDK.

```powershell
.\build.ps1                        # Debug (default)
.\build.ps1 -Configuration Release
```

Output: `bin\<Configuration>\HTPC-AVR-sync.exe`

## Credits

HTPC-AVR-sync is a fork of [HTPCAVRVolume](https://github.com/nicko88/HTPCAVRVolume) by [nicko88](https://github.com/nicko88), which provided the original proof-of-concept for intercepting Windows volume hotkeys and forwarding them to a Denon/Marantz AVR over Telnet.

The following was built on top of that foundation:

- **Persistent Telnet connection** — replaced the per-command connect/disconnect with a long-lived TCP connection and a background reader thread, eliminating the latency spike on every key press
- **Real-time AVR feedback** — the reader thread parses every line the AVR sends, so mute state, volume level, and power state stay in sync without polling
- **Absolute volume commands** — instead of sending MVUP/MVDOWN (incremental), the app now tracks volume locally and sends a single absolute `MV{level}` command per roller burst, making fast scrolling reliable and preventing drift
- **Logitech roller debouncing** — notches are accumulated for 80 ms and sent as one command, so spinning the roller quickly sends one update instead of dozens
- **Dynamic volume range** — the Denon's actual floor and ceiling are learned from the `MVMAX` response on connect; no more hard-coded limits that cause the AVR to silently ignore out-of-range commands
- **60-second keep-alive** — a periodic `ZM?` ping prevents the AVR's network interface from entering deep sleep, keeps the HDMI handshake alive, and keeps Main Zone power state synced
- **TV power sync** — polls a Samsung TV's REST API every 5 seconds; when the TV turns on, the AVR powers on after a 2-second delay (so the GPU sees the TV's EDID before the AVR comes online, preventing Windows from defaulting to a generic 1024×768 resolution); powers off when the TV does. Since v3.1 a probe is tri-state: a parsed "standby" powers the AVR off at once, but a timeout counts as *unknown* and only three consecutive failures (~15 s) are treated as a real power-off. That preserves the off-at-the-wall case while fixing a roughly weekly false PowerOff, where a single slow response from the TV's REST service dropped the AVR under a TV that had never left "on" and cost a ~3 s HDMI blip
- **Auto-reconnect** — if the TCP connection drops, the app reconnects automatically after 10 seconds, retrying every 10 seconds until the AVR answers. Since v3.2 this also covers the AVR closing the session cleanly (e.g. rebooting after an unattended firmware update), which earlier versions mistook for a live connection: they kept sending keep-alives into a dead socket and the volume keys stopped working until the app was restarted. A failed keep-alive write now also drops the connection and reconnects instead of being silently ignored
- **Headphone detection** — monitors the Windows default audio endpoint via Core Audio COM; hotkeys are automatically suspended when headphones or any non-AVR output is active and resumed when the AVR output comes back
- **Graceful error handling** — no message boxes; errors are logged in the UI; a tray notification only appears after 30 consecutive seconds of AVR failures
- **Start with Windows** — one-click autostart via the registry, exposed as a checkbox in the UI
- **Volume OSD** — a non-intrusive overlay (82×66 px, top-right corner) shows a vertical level bar and the current volume on a remapped 0–100 scale; values below 10 use half-step resolution (0.0, 0.5 … 9.5) for fine-grained feedback at low volumes; the OSD holds for 1.4 s then fades out smoothly
- **Audio device persistence** — the selected audio device's friendly name is saved alongside its GUID; if Windows reassigns the GUID on reboot or driver update, the app resolves the correct device by name automatically without any user action
- **Hotkey retry** — if hotkey registration fails at startup (another app momentarily holds the keys), the app retries silently every 5 seconds until it succeeds
- **Keep audio device alive** — a silent WASAPI shared-mode stream is held open on the AVR audio endpoint (opt-in checkbox) to prevent the Windows audio driver from power-gating the device between playback sessions; when an exclusive-mode application (e.g. a bit-streaming media player) takes the device, the keep-alive detects the session disconnect, yields cleanly, and reattaches automatically 10 seconds after the exclusive app releases the device (inspired by [soundkeeper](https://github.com/vrubleg/soundkeeper) by [vrubleg](https://github.com/vrubleg))
- **PotPlayer pass-through sync** (v3.3, opt-in) — PotPlayer's pass-through switches follow the default output: on for the AVR, off (PCM) for everything else; event-driven, and it only writes while PotPlayer is closed. v3.3 also stops the automatic device-GUID update from dropping the *Keep audio device alive* setting from the config file
- **Safer Save** (v3.4) — Save asks before replacing the saved AVR output with a different default device (*Yes* = use it, *No* = keep the AVR and save the other settings, *Cancel*), and keeps the saved device when there is no default output at all. Also fixes the device-name lookup, which failed on 64-bit Windows: Save stored a blank name, so the find-by-name recovery after Windows renumbers the AVR endpoint never had anything to match. A config saved without a name gets it filled in at the next start
- **Main Zone power sync & state tracking** (v3.5) — Denon/Marantz power sync now tracks Main Zone power state (`ZMON` / `ZMOFF` / `PWSTANDBY`) and skips redundant PowerOn/PowerOff commands when the AVR is already in the target state (checked both immediately and after the 2-second TV-wake delay). Also switches from system-wide `PWON`/`PWSTANDBY` to Main Zone `ZMON`/`ZMOFF`, so TV wake-up no longer turns on Zone 2 or forces an HDMI re-handshake when Main Zone is already on
- **Stereo desktop, surround games** (v3.6, opt-in) — the AVR output is 2-channel PCM on the desktop, so the AVR's own upmixer handles stereo sources, and 7.1 PCM (or Dolby Atmos for Home Theater) while a Steam game runs and the AVR is the default output; event-driven (Steam's `RunningAppID` registry value), headphones untouched; a tray-menu **Surround now** override covers non-Steam games and decoded multichannel films (cleared when the TV turns off)
- **LAV Audio pass-through sync** (v3.8) — the PotPlayer pass-through option also switches LAV Audio's bit-streaming (used for codecs PotPlayer hands to *System Default*), so headphones get PCM there too
- **TV backlight (HyperHDR + WLED)** (v3.9, opt-in) — local control of HyperHDR capture/LED output and a WLED strip: tray-menu toggle, automatic shut-off when the TV powers off, and automatic turn-on when PotPlayer starts while the TV is on after sunset (offline solar calculation via optional `BacklightLocation=lat,lon` or configurable dark window)
- **Log rotation and trimming** — the log file is rotated to a `.bak` on startup if it exceeds 200 KB; a mid-session trim kicks in every 500 log writes and keeps only the most recent 1,000 lines if the file grows past 500 KB, so the log never grows unbounded even during weeks-long sessions
