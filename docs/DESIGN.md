# Design notes

How Desktop Fences works, and the dead ends that shaped it.

## Language and build

Rust was the first idea, but it needs a toolchain plus MSVC build tools (several GB). Every Windows machine
already has `csc.exe` (.NET Framework 4.x, C# 5), so the app is C# + WinForms compiled by `build.ps1`, with no
SDK besides `Windows.winmd` for the media-session API. Consequence: the code sticks to C# 5 (no string
interpolation, no `?.`, no expression-bodied members).

## Fence windows

- **Per-pixel alpha.** Each fence is a `WS_EX_LAYERED` window drawn into a 32-bit ARGB bitmap and pushed with
  `UpdateLayeredWindow`, which gives real translucency and anti-aliased rounded corners. Layered windows need the
  Windows 8+ `supportedOS` entries in `app.manifest`.
- **On the desktop layer.** The first approach was to make fences *child* windows of `Progman`
  (the desktop). Two problems: WinForms re-parents child-styled forms to its hidden parking window, and on current
  Windows 11 builds layered child windows of Progman do not render at all. The approach that works is to keep fences
  top-level and set **Progman as their owner** (`GWLP_HWNDPARENT`) and push them to `HWND_BOTTOM`. Owned windows always
  stay directly above their owner, so fences sit above the wallpaper/icons, under all app windows, and survive
  *Show desktop*.
- **No focus stealing.** `WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW`: clicks work, but the fence never takes keyboard focus
  or shows in Alt-Tab (which is also why the Delete key is not used: use the right-click menu).
- Context menus are shown with a hidden, fully transparent helper form brought to the foreground first, so menus
  close properly when clicking elsewhere.

## Hiding the real desktop icons

Items are never moved. The app sets **Hidden + System** on desktop items that are in a fence (Hidden alone is not
enough when Explorer is set to show hidden files) and records each one in `hidden.txt`, so on exit, removal, or
`--restore` it only clears attributes it set itself. Items that were already hidden or system are left alone.
After changes it sends `SHCNE_ATTRIBUTES` per file and `SHCNE_UPDATEDIR` for the desktop folders, because Explorer
sometimes misses per-file notifications right after files were moved.

Shortcuts in the *Public* desktop (`C:\Users\Public\Desktop`) need admin rights to change, so they cannot be hidden
in place; the practical answer was to move them once into the user's own Desktop.

## Icon grid

The grid comes from the desktop's own list view (`SysListView32` inside `SHELLDLL_DefView`) via
`LVM_GETITEMSPACING`, with a fallback of 78 × 98 px at 96 DPI. Cells start at the work area's top-left (the taskbar
may be on the left). A fence occupies whole cells minus an 8 px gap: `W = spanX·gridX − gap`, so fences in adjacent
cells line up with uniform gaps. While dragging a fence moves freely; on release it snaps to the nearest cell, like
desktop icons. Auto-arrange lays fences out in balanced columns starting at `ArrangeStartColumn`.

## Locked sizes

- A lock is stored in grid cells (`LockW`, `LockH`), and the number of icon columns and rows follows from it, so locking
  never changes how a fence looks. An open fence adds rows of the same cells: the icons already on show do not move.
- **The closed size is the real one.** Snapping, saving and finding room for new zones use it. An open fence is only a view:
  near the bottom of the screen it is drawn higher up, but its saved place stays the same.
- **Stacking.** An open fence goes directly above the highest window owned by Progman and below the app windows. Only the
  fence itself is moved, because other programs may keep windows on the desktop layer too.

## Config and paths

Config and state live **next to the exe**, not in `%APPDATA%`: when the app is launched from a packaged (MSIX)
process, AppData writes are virtualized into that package's private folder, and the app would later read a
different, empty config. Keeping everything beside the exe avoids that and makes the app portable.

## Spotify zone

- **Track info and controls** use `GlobalSystemMediaTransportControlsSessionManager` (SMTC) through WinRT interop
  from .NET Framework (`Windows.winmd` + `System.Runtime.WindowsRuntime`). Polled every 700 ms; the progress bar is
  extrapolated between polls from the timeline's `LastUpdatedTime`. A session whose app id contains
  `MediaPreferredApp` ("Spotify") wins over the system's current session.
- **Spectrum.** Spotify does not expose a track waveform, so the bars are a live spectrum of the speakers: WASAPI
  loopback capture of the default render device (raw COM interop, MTA thread), mono mix into a ring buffer,
  2048-point Hann-windowed FFT at ~30 fps, log-spaced bands from 40 Hz to 16 kHz, fast attack / slow decay and
  falling peak caps. It follows default-device changes every 3 s.
- **Pinned corner.** The widget takes the bottom-right 5 × 2 grid cells of the primary screen. The presets panel
  expands upwards by 2 more cells with a short ease animation; position, size and pixels are updated in a single
  `UpdateLayeredWindow` call so the bottom edge never jumps.

## Sound presets

Windows has no public API for a system-wide equalizer, and the Realtek Audio Console cannot be driven by other
programs, so presets go through **Equalizer APO**, which processes audio as a system APO and reloads its text config
instantly. The app owns one file, `desktopfences-eq.txt`, in Equalizer APO's config folder and makes `config.txt`
include only that file (the original is backed up as `config.before-desktopfences.txt`). Each preset is a 10-band
`GraphicEQ` line (31 Hz … 16 kHz) plus `Preamp: -max(gain)` so boosts never clip.

## Connection bubble

- **State** comes from WinRT `NetworkInformation` (Windows' own connectivity check), refreshed on
  `NetworkStatusChanged` and every 5 s. The app sends no probe of its own.
- **Which connection.** The profile Windows routes internet traffic through wins, so a LAN cable without internet does
  not hide a working Wi-Fi. Hyper-V / WSL switches (`vEthernet ...`) are ignored unless they carry the traffic.
- **Wi-Fi name.** Windows numbers networks it has seen before ("Home 2"), and reading the real SSID needs the location
  permission. The label is therefore compared with the saved Wi-Fi profiles, which keep the original name.
- **No false alarms.** Getting worse must last 1.5 s before it is announced; getting better is announced at once. A
  network that just came up gets 10 s ("connecting") before it is called "no internet".
- **Floating.** An announcement makes the window topmost with `SWP_NOOWNERZORDER` (otherwise its owner, the desktop,
  would be raised too), then sends it back to `HWND_BOTTOM`. `SHQueryUserNotificationState` reports "busy" all the time
  when a transparent overlay such as NVIDIA's covers the screen, so full-screen apps are detected by the size of the
  foreground window instead.

## Device Radar

- **Sweep only on request.** Networks with cameras and controllers should not be probed all the time, so the full sweep
  runs only from the Scan button, 48 pings at a time. Networks larger than a /24 are limited to the /24 around the PC;
  virtual adapters (Hyper-V, WSL, VPNs) are skipped.
- **Devices that ignore ping.** Pinging an address makes Windows look up its MAC, so after the sweep the ARP table
  (`GetIpNetTable`) also lists silent devices. `SendARP` then confirms them, because the table keeps old entries.
- **Identity is the MAC, not the IP.** When a pinned address stops answering, its MAC is looked for elsewhere in the
  table and the device is followed. When the address answers with another MAC, the device is shown as offline
  ("address taken by another device") instead of falsely online.
- **Two misses.** One lost ping on Wi-Fi is normal; a device is called offline after two failed checks in a row.
- **Command lines.** Addresses and user names end up as arguments of `ssh`, `vncviewer` and `mstsc`, so they must match a
  strict pattern (no spaces, no leading dash, no shell characters). Names from the network are only ever displayed.
- **Saved VNC logins** are read from *VNC at home* (`%APPDATA%\VNC at home\devices.json`), so a password is entered and kept
  in one place. The file holds passwords encrypted with DPAPI for the Windows account; the radar decrypts one only when
  connecting, never writes the file, and passes it to TigerVNC as `VNC_USERNAME` / `VNC_PASSWORD` in the environment of that
  one process, not as an argument. Entries are matched by MAC, and if the address is now used by another MAC nothing is
  opened, so a password is not sent to the wrong machine.

## Performance graphs

- **Two clocks.** A sampler thread reads everything every 100 ms; a drawing thread draws once per screen refresh, paced by
  `DwmFlush`. The graph shows real readings only, about half a second late, so that the step being drawn is always finished.
- **No shimmer.** Readings are averaged into slots on a fixed time raster (about 1.5 px each). A finished slot never changes
  and just moves left by fractions of a pixel; averaging relative to "now" instead makes a scrolling graph flicker.
- **Cheap frames.** GDI+ draws into a DIB section that is handed to `UpdateLayeredWindow` directly. Text and background are
  cached and redrawn twice a second; only the curves are drawn per frame. Measured: 0.6 ms per frame, 60.0 fps.
- **Pausing.** `WindowFromPoint` on a grid of 20 points tells whether any part is in sight; it skips click-through overlays
  by itself. While covered, only the sampling goes on, so the history is complete when the zone is uncovered.
- **Sources.** `GetSystemTimes`, `GlobalMemoryStatusEx`, `IOCTL_DISK_PERFORMANCE` (works without admin when the drive is
  opened with access 0), the adapters' byte counters, and NVML. Checked against Windows' performance counters and
  `nvidia-smi`. NVML's "current" GPU load changes only every 0.5 s; its sample buffer has a value every 0.2 s.
- **Threads and windows.** The UI thread never waits on a lock shared with the drawing thread: `UpdateLayeredWindow` can
  send messages to the UI thread, and waiting for each other would hang the app. The position is passed as one atomic value.
