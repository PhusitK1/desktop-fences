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
