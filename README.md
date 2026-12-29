# Desktop Fences

A small, home-made take on desktop "fences" for Windows 11: translucent zones on the desktop that
group your shortcuts and folders, snap to the desktop icon grid, and resize themselves to fit what is
inside. It also ships a **Spotify zone**: a now-playing widget pinned to the bottom-right corner with
playback controls, a live audio spectrum, and expandable sound presets (Bass Boost, Rock, Pop, ...).

One small `.exe` (~75 KB), no runtime to install, built with the C# compiler that comes with Windows.

> **ภาษาไทยโดยย่อ** — โปรแกรมจัดไอคอนบนเดสก์ท็อปเป็นโซน (Fences) แบบโปร่งแสง ลากไฟล์/โฟลเดอร์เข้าโซนได้
> โซนขยายตามจำนวนของข้างในและเรียงตรง grid ของไอคอน Windows พร้อมโซน Spotify ที่มุมขวาล่าง
> แสดงเพลงที่กำลังเล่น ปุ่มควบคุม กราฟคลื่นเสียงแบบเรียลไทม์ และ preset เสียง (ผ่าน Equalizer APO)
> และ bubble มุมขวาบนที่บอกสถานะการเชื่อมต่อ Wi-Fi/LAN
> และ Device Radar ที่แสดงอุปกรณ์ในเครือข่ายพร้อมปุ่ม VNC/SSH/เว็บ
> และกราฟ CPU / GPU / RAM / Disk / Network ที่ลื่น 60 fps

## The idea

Windows has no built-in way to group desktop icons. Commercial tools exist; this project explores how far
you get with a few hundred lines of plain Win32 + WinForms:

- **Zones, not folders.** Items stay exactly where they are on disk. A fence only *shows* them; the real
  desktop icon is hidden, and comes back the moment you remove the item or quit.
- **Feels like the desktop.** Fences live on the desktop layer (under every app window, above the wallpaper),
  survive *Show desktop*, and snap to the same 78 × 98 px grid that Explorer uses for icons.
- **Zero-config sizing.** A fence grows sideways up to `MaxColumns`, then adds rows, and always occupies whole
  grid cells so edges line up. Happy with the size? *Lock size* keeps it, and a button opens the fence when it holds more.
- **A desktop that does something.** The Spotify zone turns the bottom-right corner into a small music player
  with a real-time spectrum of what the speakers are playing, and one-click sound presets.

## Features

### Fences
- Translucent, rounded zones with a title bar; icons are the real shell icons (no shortcut arrows).
- Drag files/folders from the desktop or Explorer onto a fence to add them.
- Double-click to open. Right-click an item: *Open*, *Open file location*, *Move to fence*,
  *Remove from fence (back to desktop)*, *Delete (move to Recycle Bin)*.
- Right-click a fence: *Rename*, *Add files...*, *Add folder...*, *Delete fence*, *New fence*. Deleting a fence
  asks first, in large letters: *Cancel* is the default and *Delete* only works after two seconds. Files are never deleted.
- **Lock size** (right-click a fence, or *Lock fence sizes* in the tray menu for all): the fence keeps its size whatever is
  added. Items that do not fit are counted on a button in the title bar (*+3*); click it to open the fence over whatever is
  below, and again to close it. One fence is open at a time.
- Drag a fence by its title bar; it snaps to the icon grid on release.
- Tray menu: *New fence*, *Auto-arrange fences*, *Snap to icon grid*, *Lock fence sizes*, *Show media player*,
  *Show connection bubble*, *Show Device Radar*, *Show performance graphs*, *Show credits*, *Show clock*, *Reload config*, *Open config file*, *Start with Windows*, *Exit (show desktop icons again)*.

### Spotify zone (media widget)
- Pinned to the bottom-right grid cells; follows resolution / taskbar changes.
- Album art, title, artist, play/pause, previous, next, shuffle, repeat (off → all → one), seekable progress bar.
- Live spectrum bars (log-spaced, peak caps) from the default output device.
- Works with the Spotify app and anything else that publishes Windows media controls (Spotify web, YouTube in a
  browser, ...); a Spotify session is preferred when several are playing.
- **Sound presets** — the *EQ* button expands a panel (upwards) with a response-curve preview and 12 presets:
  Flat, Bass Boost, Deep Bass, Rock, Pop, Hip-Hop, Electronic, Jazz, Classical, Acoustic, Vocal, Treble Boost.
  Presets are applied system-wide through [Equalizer APO](https://sourceforge.net/projects/equalizerapo/), with
  automatic preamp headroom so boosts do not clip.

### Connection bubble
- A round Wi-Fi / LAN icon in the top-right grid cell. Colour (plus a small badge) shows the state: green = internet
  works, blue = connecting, amber `!` = connected without internet or sign-in needed, red `×` = not connected.
- When the connection changes it expands to *Connection established to Wi-Fi: name*, floating above open windows for a
  few seconds without taking focus, then collapses back to the icon on the desktop. It stays down while a full-screen
  app is in use.
- With Wi-Fi and LAN both plugged in it shows the one that carries the internet traffic and mentions the other.
- Click to peek; right-click for *Choose Wi-Fi network* and *Network settings*.

### Device Radar
- A zone for the devices on your network: Raspberry Pis, cameras, controllers, other PCs. Each pinned device shows a live
  status dot (filled green = online, hollow red = offline), its address and latency.
- One-click **VNC**, **SSH**, **WEB** and **RDP** buttons for the services found on it. VNC uses TigerVNC, RealVNC or
  TightVNC, whichever is installed; SSH asks for the user name once.
- With TigerVNC, a desktop opens full screen (F8 = viewer menu) and logs in with the login saved in the companion program
  *VNC at home*, if there is one for that device. Without one, the viewer asks. Right-click for *Open VNC in a window*.
- **Scan** sweeps the local networks (about 10 s) and lists what it finds, including devices that ignore ping; *+ Pin* keeps
  one. Right-click to add a device by address, rename, copy the address or remove.
- Pinned devices are followed by MAC address when DHCP gives them a new IP.
- The sweep runs only when you press Scan. In between, only pinned devices are contacted, every 10 s.

### Performance graphs
- CPU, GPU, RAM, disk and network as scrolling graphs, drawn at the full refresh rate of the screen (60 fps here) from ten
  readings per second. Costs about 0.2 % of a 24-core PC, and nothing while other windows cover it.
- Current value and peak or details per row: GPU temperature and video memory, RAM in GB, download and upload.
- Percentages use a fixed 0-100 scale; disk (all drives together) and network scale to what is on show.
- Right-click for the time range (15 / 30 / 60 / 120 s). GPU readings need an NVIDIA card.

### Clock
- A digital clock with the date, two grid cells wide. Drag it anywhere; right-click to turn the seconds off.

### Credits
- A one-line strip in the bottom-left corner; click it to open the project page. The text is `Credits` in the config.

## Requirements

- Windows 10 1809+ / Windows 11 (developed on Windows 11).
- .NET Framework 4.x (preinstalled on Windows).
- To **build**: the Windows 10/11 SDK (only `Windows.winmd` is used, for the media-session API).
- For **sound presets**: Equalizer APO installed and enabled on your output device (its Configurator), then a reboot.

## Build & run

```powershell
.\build.ps1          # produces DesktopFences.exe next to the sources
.\DesktopFences.exe
```

On first run, copy `fences.example.json` to `fences.json` (or just start the app: it creates a default fence)
and edit names/items. Items on the desktop are listed by name; anything else by full path.

If the app ever exits abnormally and desktop icons stay hidden:

```powershell
.\DesktopFences.exe --restore
```

## Configuration (`fences.json`, next to the exe)

| Key | Default | Meaning |
|---|---|---|
| `IconSize` | 48 | icon size in px at 100 % scaling |
| `MaxColumns` | 4 | columns before a fence adds a row |
| `HideOriginals` | true | hide the real desktop icons of fenced items |
| `SnapToGrid` | true | snap fences to the desktop icon grid |
| `ArrangeStartColumn` | 1 | first grid column used by auto-arrange (column 0 keeps This PC, Recycle Bin, ...) |
| `MediaWidget` | true | show the Spotify zone |
| `MediaPreferredApp` | "Spotify" | media session to prefer (matched against the player's app id) |
| `EqPreset` | "Flat" | current sound preset |
| `NetBubble` | true | show the connection bubble |
| `Radar`, `RadarX`, `RadarY` | true | show the Device Radar, and where |
| `Perf`, `PerfX`, `PerfY` | true | show the performance graphs, and where |
| `PerfSeconds` | 60 | time range of the graphs |
| `ShowCredits`, `Credits` | true | show the credits strip, and its text |
| `Clock`, `ClockX`, `ClockY` | true | show the clock, and where |
| `ClockSeconds` | true | show the seconds |
| `Devices[]` | — | pinned devices: `Name`, `Host`, `Mac`, `Kind`, `SshUser`, `Ports[]` |
| `Fences[]` | — | `Name`, `X`, `Y` (screen px, written by the app), `LockW`, `LockH` (locked size in grid cells, 0 = fit the content), `Items[]` |

`hidden.txt` (also next to the exe) records which icons the app hid, so it only ever un-hides its own changes.

## Project layout

| File | What it does |
|---|---|
| `Program.cs` | config, desktop-icon hiding, fence windows, grid snapping, tray menu, app lifetime |
| `MediaWidget.cs` | the Spotify zone: media session (SMTC), layout/rendering, controls, presets panel |
| `NetBubble.cs` | the connection bubble: reading the network state, announcing changes, drawing |
| `RadarWidget.cs` | the Device Radar zone: rows, buttons, status, opening connections |
| `Lan.cs` | network sweep, device identification and status checks |
| `VncAtHome.cs` | reads the logins saved by *VNC at home* (read-only) |
| `PerfWidget.cs` | the performance zone: drawing thread, graphs, numbers |
| `Perf.cs` | reading CPU, GPU, memory, disk and network load |
| `ClockWidget.cs` | the clock |
| `CreditsWidget.cs` | the credits strip |
| `DeleteFenceDialog.cs` | the question before a fence is deleted |
| `Audio.cs` | WASAPI loopback capture (COM interop) and FFT spectrum |
| `Equalizer.cs` | sound presets and Equalizer APO config writing |
| `build.ps1` | build script (`csc.exe` from .NET Framework + Windows SDK metadata) |
| `app.manifest` | Windows 8+ compatibility (needed for layered windows) and DPI awareness |
| `docs/DESIGN.md` | how it works, and why it is built this way |

## Ideas / roadmap

- Rename items from the fence; follow renames/deletes done in Explorer (file watcher).
- Drag items between fences and back out to the desktop.
- Roll up a fence to its title bar (double-click), per-fence colours and opacity.
- Multi-monitor and per-monitor DPI.
- Detect shortcuts that installers recreate on the Public Desktop and offer to fence them.
- Spotify zone: volume slider, custom EQ band editor, capture only the player's audio (per-process loopback),
  lyrics / up-next, compact mode.

## Notes

- Hidden icons use the *Hidden + System* attributes, so they stay hidden even with "show hidden files" on
  (but not with "show protected operating system files").
- The spectrum shows everything the speakers play, not only Spotify.
- Not affiliated with Spotify or Stardock; "Spotify" here just names the zone's purpose.

## License

[MIT](LICENSE) © 2026 Phusit Koedsak na waengnoi
