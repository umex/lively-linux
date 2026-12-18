# Processes and IPC

Lively Linux runs as three kinds of processes:

```
 lively (Avalonia UI)                 lively-daemon (core)                  players
 ───────────────────                  ────────────────────                  ───────
 io.github.lively_linux.Lively        io.github.lively_linux.Daemon
 org.freedesktop.Application  ◄─┐     /io/github/lively_linux/Core
                                │     io.github.lively_linux.Core1
 CoreClient ── D-Bus calls ─────┼───► CoreDBusServer ── WallpaperService ──► lively-player-mpv (DP-1)
            ◄─ D-Bus signals ───┼──── (WallpaperChanged, DisplaysChanged,   ├─► lively-player-web (DP-3)
                                │      Error, PausedChanged,                │   JSON lines on stdin/stdout
 second `lively` ── Activate ───┘      AutoPauseChanged, WallpaperUpdated,  └── one process per display
                    or Open            WallpaperDeleted,
                                       WallpaperPropertiesChanged,
                                       SettingsChanged, Quitting)
```

- **lively** is a pure client. On start it takes the UI bus name (single instance), makes sure
  `lively-daemon` owns the daemon bus name (D-Bus activation, else it starts the daemon itself,
  see [Start-up](#start-up)), then talks to it over the session bus.
- **lively-daemon** hosts `lively.Core`: displays, settings, the wallpaper layout, the import of
  videos, web pages, website addresses and Lively packages, the export and deletion of wallpapers,
  the users' `LivelyProperties.json` values, the now-playing track of MPRIS players, the
  [power rules](#power-rules), the player processes and the [tray icon](#tray-icon). It keeps
  running when the UI is closed, unless the **Close to system tray** setting is off
  ([Single instance](#single-instance)). When it quits, an open UI exits too.
- **Players** render one wallpaper on one display or, for a [span](#core1-methods-and-signals)
  wallpaper, one web page across all displays:

  | Session | `video`, `gif` | `web`, `webaudio`, `url` | Other wallpaper types |
  | --- | --- | --- | --- |
  | Wayland | `lively-player-mpv` (libmpv on a `wlr-layer-shell` background surface) | `lively-player-web` (QtWebEngine on a `wlr-layer-shell` background surface) | `lively-player-dummy` |
  | X11, unknown session, fake displays (`--displays`) | `lively-player-dummy` | `lively-player-dummy` | `lively-player-dummy` |

  `lively-player-dummy` speaks the protocol but renders nothing. On a Wayland compositor without
  `zwlr_layer_shell_v1` (GNOME) videos and web pages still go to their players, which fail with
  that reason (`PlayerFailed` and an `Error` signal). When `lively-player-web` was not built (see
  the [README](../README.md#building)), `SetWallpaper` fails with `PlayerFailed` and a message that
  names the packages needed to build it.

## Bus names, paths, interfaces

| What | Value |
| --- | --- |
| Daemon bus name | `io.github.lively_linux.Daemon` |
| Core object path | `/io/github/lively_linux/Core` |
| Core interface | `io.github.lively_linux.Core1` ([XML](../src/lively/lively.Ipc/dbus-xml/io.github.lively_linux.Core1.xml)) |
| UI bus name | `io.github.lively_linux.Lively` |
| UI object path | `/io/github/lively_linux/Lively` |
| UI interface | `org.freedesktop.Application` ([XML](../src/lively/lively.Ipc/dbus-xml/org.freedesktop.Application.xml)) |
| Tray icon bus name | `org.kde.StatusNotifierItem-<pid>-<n>`, while the icon is shown ([Tray icon](#tray-icon)) |
| Tray icon object path | `/StatusNotifierItem`, `org.kde.StatusNotifierItem` ([XML](../src/lively/lively.Ipc/dbus-xml/org.kde.StatusNotifierItem.xml)) |
| Tray menu object path | `/MenuBar`, `com.canonical.dbusmenu` ([XML](../src/lively/lively.Ipc/dbus-xml/com.canonical.dbusmenu.xml)) |
| Error names | `io.github.lively_linux.Error.*` (below) |

The C# side is generated from the XML files by `Tmds.DBus.Generator` (proxies in `lively.Ipc`,
handlers in `lively.Core` and `lively`). The constants live in `lively.Common/Constants.cs`
(`Constants.DBus`).

## Core1 methods and signals

| Member | Signature | Description |
| --- | --- | --- |
| `GetDisplays` | → `a(ss(iiii)db)` | `(id, description, (x, y, width, height), scale, primary)` per connected display. Exactly one is primary. |
| `GetWallpapers` | → `a(ss)` | `(display id, wallpaper folder)` of the running wallpapers; a span wallpaper is one entry, `span`. |
| `SetWallpaper` | `ss` (folder, display) → | Starts the wallpaper in `folder` on `display` (`span`: across all displays, see below), replacing the one running there, and records it in the layout. Returns once the player reported `msg_wploaded` (at most 15 s), or fails. |
| `CloseWallpaper` | `s` (display) → | Closes the wallpaper on `display` (or `span`) and removes it from the layout. An unknown id is not an error (it may belong to an unplugged display). |
| `CloseAllWallpapers` | → | Closes every wallpaper and clears the layout. |
| `GetSettings` | → `s` | Settings as JSON. |
| `SetSettings` | `s` → | Replaces the settings with the given JSON object, saves them and sends `SettingsChanged`. A changed `WallpaperVolume` (0-100, 0 = muted) applies to the running wallpapers at once; `Startup` writes or removes the autostart entry. |
| `SetPaused` | `b` → | The user's pause: pauses (`true`) or resumes (`false`) every wallpaper (`cmd_suspend` / `cmd_resume`). Wallpapers started while paused are paused once loaded. While an automatic pause reason is active (`GetAutoPause`) the wallpapers stay paused after `SetPaused(false)`. Not persisted: a new daemon starts unpaused. |
| `GetPaused` | → `b` | Whether the user paused the wallpapers (`SetPaused`). Automatic pause reasons do not change it. |
| `GetAutoPause` | → `as` | The automatic pause reasons that are active, sorted: `battery`, `power-saver` ([Power rules](#power-rules)); empty when none is. The wallpapers are paused while the user paused them or any reason is active. |
| `ImportVideo` | `s` (path) → `s` (folder) | Copies the video at the absolute `path` into a new folder under `library/wallpapers` (with `thumbnail.jpg`, an animated `preview.gif` when ffmpeg could make one, and a `LivelyInfo.json` of type `video`) and returns that folder. The folder name is the file name in lower case `a-z0-9-` (at most 60 characters), with `-2`, `-3`, … when taken. Needs `ffmpeg` and `ffprobe` on the daemon's PATH. No signal is sent; the caller adds the folder to its library. |
| `ImportWeb` | `s` (path) → `s` (folder) | Copies a web page into a new folder under `library/wallpapers` and returns that folder. An `.html`/`.htm` file is copied alone. A folder is copied with its subfolders; its page is `index.html`, else `index.htm`, else its only top-level HTML file (none or several is an error). The title is the page's `<title>` (first 64 KiB, at most 100 characters), else the file or folder name. A folder that already has a `LivelyInfo.json` of type `web` or `webaudio` keeps it (other types are refused). A folder that is or contains the library is refused. Symbolic links to directories, and links that leave the folder, are skipped. `LivelyInfo.json` is written last, without a thumbnail. |
| `AddUrl` | `s` (url) → `s` (folder) | Adds an absolute `http`/`https` address with a host as a new `url` wallpaper (`FileName` is the normalized address, the title is host and path) and returns its folder. No network access. Addresses with a user name or password are refused; error messages and logs never contain them. The same address twice gives two folders. |
| `ImportPackage` | `s` (path) → `s` (folder) | Extracts the Lively wallpaper package (`.zip`) at the absolute `path` into a new folder under `library/wallpapers` and returns that folder ([Wallpaper packages](#wallpaper-packages)). Only `video`, `gif`, `web`, `webaudio` and `url` wallpapers are accepted. The folder name is the title in lower case `a-z0-9-`, with `-2`, `-3`, … when taken. No signal is sent; the caller adds the folder to its library. |
| `ExportWallpaper` | `ss` (folder, path) → | Writes the wallpaper in `folder` as a Lively wallpaper package to the absolute `path`, replacing an existing file. The folder is not changed. |
| `DeleteWallpaper` | `s` (folder) → | Closes the wallpaper in `folder` on every display it runs on (`span` included), removes it from the layout (also entries of unplugged displays) and its [copies of the properties](#the-users-copy), deletes the folder and sends `WallpaperDeleted`. Only folders directly in `library/wallpapers` or `library/saveData/wptmp` that have a `LivelyInfo.json`. |
| `GetWallpaperProperties` | `s` (display) → `s` (properties) | The `LivelyProperties.json` text of the wallpaper running on `display` (or `span`), with the user's values for that display ([the display's copy](#the-users-copy)). |
| `SetWallpaperProperty` | `sss` (display, name, value) → | Sets property `name` from `value`, a JSON literal ([value types](#value-types); `null` presses a button), saves it in the display's copy (not for buttons) and sends the `lp_*` message to that display's player only. |
| `ResetWallpaperProperties` | `s` (display) → | Replaces the display's copy with the wallpaper's own file and sends the player `lp_button` `lively_default_settings_reload` with `IsDefault:true`, so the page gets every default again. |
| `Quit` | → | Closes the wallpapers (the layout is kept) and exits the daemon. Before its reply it marks the daemon stopping and sends `Quitting`, so a client that has the reply finds `GetStopping` true, and an open UI exits too. The UI sends it with the `NO_AUTO_START` flag, so the bus never starts a daemon only for it to quit; with no owner the call fails with `org.freedesktop.DBus.Error.NameHasNoOwner`. |
| `GetStopping` | → `b` | `true` from the start of the daemon's orderly stop, just before `Quitting`, until its bus name goes; `false` before. The stop starts before the `Quit` reply, when the tray's Quit is chosen, or on SIGTERM. The daemon keeps its name while it closes its players, so a UI that starts in that time waits for the name to go before it starts a new daemon ([Start-up](#start-up)). A daemon from before Phase 6.5 has no such method (`UnknownMethod`); the UI takes it as not stopping while it still owns the name. |
| signal `WallpaperChanged` | `ss` (display, folder) | A wallpaper started, or closed when `folder` is `""`; `display` is `span` for a span wallpaper. Sent for every change, also for those made by other clients, restores and crashed players. |
| signal `DisplaysChanged` | | The display list changed; call `GetDisplays`. |
| signal `Error` | `ss` (display, message) | A player failed to load or exited unexpectedly (`span` for a span wallpaper). |
| signal `PausedChanged` | `b` (paused) | The user's pause changed (sent only on a change). |
| signal `AutoPauseChanged` | `as` (reasons) | The automatic pause reasons changed; `reasons` is the new list, as `GetAutoPause` returns it (sent only on a change). |
| signal `WallpaperUpdated` | `s` (folder) | The `LivelyInfo.json` of a wallpaper folder changed; reload that folder. Sent when a web wallpaper got its thumbnail ([Thumbnails](#thumbnails-of-web-wallpapers)). |
| signal `WallpaperDeleted` | `s` (folder) | `DeleteWallpaper` deleted the wallpaper folder (absolute, no trailing `/`); remove its tile. Sent after the `WallpaperChanged(display, "")` signals of the displays it ran on. |
| signal `WallpaperPropertiesChanged` | `s` (display) | A property of the wallpaper on `display` was set, a button pressed, or the properties were reset (by any client); call `GetWallpaperProperties`. |
| signal `SettingsChanged` | `s` (settings) | `SetSettings` (by any client) replaced the settings; `settings` is the new JSON, the same text `GetSettings` returns ([Settings JSON](#settings-json)). Sent after every successful `SetSettings`, also when nothing changed, before its reply, and in the order of the calls; not sent for a `SetSettings` that failed. |
| signal `Quitting` | | The daemon is stopping in order: `Quit`, the tray's Quit, or SIGTERM (`systemctl --user stop`, a logout). Sent once, first: before the `Quit` reply, before the tray icon and the wallpapers close, and after `GetStopping` turned `true`; the daemon's bus name goes last, so clients see `Quitting` before the name loses its owner. The UI exits when it gets it ([Single instance](#single-instance)). Not sent when the daemon crashes or is killed (SIGKILL). |

Rules:

- **`""` means the primary display** for `SetWallpaper`, `CloseWallpaper` and the three properties
  methods.
- The primary display is the first output of `kde_output_order_v1` (KDE's priority order,
  `kscreen-doctor` "priority 1") when the compositor advertises it, else the output named by
  `kde_primary_output_v1`. Without either (core Wayland has no primary concept), or when the named
  output is not listed, it is the output at (0, 0), else the first by (y, x, id). KWin in Plasma 6.8
  advertises `kde_output_order_v1` only.
- `folder` must be an absolute path to a folder that contains `LivelyInfo.json`; a trailing `/` is
  ignored. It does not have to be inside the library, except for `DeleteWallpaper`.
- The display id is the Wayland output name (`DP-1`, `HDMI-A-1`, ...). Scale is the integer
  `wl_output` scale, sent as a double so that fractional scales fit later.
- The layout (`WallpaperLayout.json`) is the user's intent. At start the daemon restores every
  entry whose display is connected; entries of unplugged displays are kept and restored when the
  display comes back (displays are polled every 5 s).
- **`span` means all displays:** a pseudo display id that runs one web wallpaper across every
  connected display (upstream Lively's "Span" arrangement).
  - `SetWallpaper`, `CloseWallpaper` and the three properties methods accept it; `GetWallpapers`,
    `WallpaperChanged` and `Error` use it. `""` never means `span`. With no display connected,
    `SetWallpaper` and the properties methods give `DisplayNotFound` for `span`.
  - `GetDisplays` lists the real displays only; a client adds the entry itself (the UI's Library
    page ends its Display box with **All displays (span, 7040x1440)**).
  - Its geometry is the bounding box of the displays in logical pixels: X and Y are the smallest,
    each display covers `X .. X + Width/Scale` and `Y .. Y + Height/Scale`. Its scale is the
    largest. It is never primary.
  - Only `web`, `webaudio` and `url` wallpapers can span; others fail with `NotSupported` before
    anything is closed.
  - Replace and forget: setting `span` closes every per-display wallpaper
    (`WallpaperChanged(display, "")` for each) and removes every per-display layout entry, also
    those of unplugged displays; setting a wallpaper on one display closes the span wallpaper and
    removes its entry. They are closed and forgotten before the new player
    starts, so they stay closed and forgotten when it fails. The layout holds either one `span`
    entry or per-display entries, never both.
  - Restore: a `span` entry waits until at least one display is connected and then spans the
    displays connected at that moment.
  - Display changes: any change of the display list or of a display (position, mode, scale, …)
    restarts a running span wallpaper on the new bounding box (`WallpaperChanged("span", "")`, then
    with the folder). When no display is left it is closed and its entry kept. When the player
    notices the change first it exits (`outputs changed`, see [Span mode](#span-mode)), which gives
    an `Error("span", …)` as any unexpected exit; the next display poll starts it again.
  - The span wallpaper has its own player arguments ([Launch](#launch)) and its own copy of the
    properties ([below](#the-users-copy)).

### Errors

| Error name | When |
| --- | --- |
| `io.github.lively_linux.Error.WallpaperNotFound` | The folder is relative, missing, or has no readable `LivelyInfo.json`; for `SetWallpaper` also when the folder was deleted while the call waited for an earlier wallpaper change (nothing is closed then). For `DeleteWallpaper` also a folder that is not directly in a library folder, or is hidden (its name starts with `.`). |
| `io.github.lively_linux.Error.DisplayNotFound` | No display with that id is connected (or `""` or `span` and no display at all). |
| `io.github.lively_linux.Error.PlayerFailed` | The wallpaper file is missing, the player could not start, reported `Success:false`, exited early, or did not load within 15 s. |
| `io.github.lively_linux.Error.InvalidSettings` | `SetSettings` got malformed JSON or not a JSON object. |
| `io.github.lively_linux.Error.ImportFailed` | `ImportVideo` got a relative or missing path, the file has no video stream, or ffmpeg/ffprobe is missing or failed; `ImportWeb` found no usable page or a refused folder; `AddUrl` got no absolute http(s) address; `ImportPackage` got a relative or missing path, a file that is not a zip, a zip without a top-level `LivelyInfo.json`, of a type that cannot be played (the message names it), too large, with an entry outside its folder, or whose wallpaper file is missing or named by an absolute path. Nothing is left in the library. |
| `io.github.lively_linux.Error.NoProperties` | No wallpaper runs on the display, or it has no (valid) `LivelyProperties.json`. |
| `io.github.lively_linux.Error.InvalidProperty` | `SetWallpaperProperty` got an unknown or read-only property (label, unknown type), a value that is empty or not one JSON literal, or one the property does not accept. |
| `io.github.lively_linux.Error.NotSupported` | `SetWallpaper` on `span` with a wallpaper that is not `web`, `webaudio` or `url` (`Only web wallpapers (web, webaudio, url) can span all displays; "<title>" is a <type> wallpaper.`). Nothing is closed. |
| `io.github.lively_linux.Error.Failed` | `ExportWallpaper` got a path that is relative, in a missing folder, a folder, or inside the wallpaper folder, the wallpaper is a web page named by an absolute path, or writing failed; `DeleteWallpaper` could not move the folder (nothing was changed). Anything else, for example a call that arrives while the daemon shuts down. |

### Settings JSON

`SettingsModel` serialized by Newtonsoft.Json, compact:

```json
{"AppVersion":"1.0.0.0","Language":"en-US","Startup":false,"IsFirstRun":true,"WallpaperVolume":0,"AnimatedPreviews":true,"ShowTrayIcon":true,"CloseToTray":true,"PauseOnBattery":false,"PauseInPowerSaver":false}
```

| Property | Default | Meaning |
| --- | --- | --- |
| `AppVersion` | the `lively.Models` assembly version | Version of the settings model that wrote the file. |
| `Language` | the daemon's culture, e.g. `en-US` | Not used yet (no localization). |
| `Startup` | `false` | Start `lively-daemon` at login ([Start-up](#start-up)). |
| `IsFirstRun` | `true` in a new file | Not used yet. |
| `WallpaperVolume` | `0` (muted) | Volume of every running wallpaper, 0-100. |
| `AnimatedPreviews` | `true` | Library tiles play their animated preview while the pointer is over them. |
| `ShowTrayIcon` | `true` | Not used since [Phase 6.5](../REVIVAL_PLAN.md#phase-65--close-to-system-tray-done): `lively-daemon` always shows its [tray icon](#tray-icon). Kept, so that files that have it still load and keep it. |
| `CloseToTray` | `true` | Closing the UI window leaves `lively-daemon`, the wallpapers and the tray icon running. When `false`, closing it also quits `lively-daemon` ([Single instance](#single-instance)). |
| `PauseOnBattery` | `false` | Every wallpaper is paused while the computer runs on battery ([Power rules](#power-rules)). |
| `PauseInPowerSaver` | `false` | Every wallpaper is paused while the power-saver power profile is active ([Power rules](#power-rules)). |

`SetSettings` replaces the whole object; missing properties get their defaults, so a client that
changes one setting sends back what `GetSettings` returned with that one changed
([example](#examples-with-busctl)). The same holds for
a `Settings.json` written by an older version: `AnimatedPreviews`, `ShowTrayIcon` and `CloseToTray` are
then `true`, `PauseOnBattery` and `PauseInPowerSaver` `false` (the defaults are set in `SettingsModel`'s
initializers, and Newtonsoft.Json only sets the properties the file has).

After an update, restart a `lively-daemon` that was already running (`Quit`, then start Lively or
the daemon again). The old daemon does not know the new properties: it drops them from every
`SetSettings` and from `Settings.json`, and its `GetSettings` does not return them.

`WallpaperVolume` is 0 (muted) by default, so wallpapers start without sound. The UI's Library page
has a **Mute**/**Unmute** button and a 0-100 slider for it, and the Settings page has the same
value on a slider of its own. A change is written 300 ms after the last slider move, or at once for
the button; Unmute restores the last volume above 0, else 50. The Settings page's switches
(**Start at login**, **Close to system tray**, **Pause on battery**, **Pause in power-saver mode**,
**Animated previews**) are written when flipped. `ShowTrayIcon` has no switch since Phase 6.5.

The UI keeps one copy of the settings for all its pages. Every write is `GetSettings`, then
`SetSettings` of the same object with the one setting changed, one write at a time, so the pages
do not undo each other's changes; a change another client makes between the two calls is lost
(the bus has no compare-and-set). The UI follows `SettingsChanged`, so a change made with `busctl`
or another client shows on both pages, usually within a moment and at most about 250 ms plus one
`GetSettings` call later. It does not apply a signal while it reads or writes, or within 250 ms
after: the echo of its own last write (the first signal with that JSON) is dropped, and any other
signal makes it call `GetSettings` again once that time is over. A slider that waits for its 300 ms
keeps the user's value; after a failed write it goes back to the core's value. When
`lively-daemon` loses its bus name the Library and Settings pages are disabled; when the name has
an owner again (a restarted daemon) the UI reads the displays, the running wallpapers, the paused
state, the automatic pause reasons and the settings again.

### Concurrency

Method calls run on the thread pool, so a `SetWallpaper` waiting for its player does not block
other calls. Wallpaper changes are serialized in the daemon: a second `SetWallpaper` waits for the
first. The player load timeout (15 s) stays below the usual D-Bus client call timeout
(25 s in libdbus, sd-bus and busctl). Imports and exports have no time limit of their own: a large
video or package can take longer than that client timeout (`busctl --timeout=300 …`); the UI waits
without a limit. `DeleteWallpaper` waits for the wallpaper's players to close, which is serialized
with the other wallpaper changes.

### Wallpaper packages

A Lively wallpaper package is a `.zip` with the files of a wallpaper folder at its top level, among
them `LivelyInfo.json`: the layout upstream Lively's Export writes and its Import reads. The
`LivelyInfo.json` of upstream keeps `Type` as a number: 0 `app`, 1 `web`, 2 `webaudio`, 3 `url`,
4 `bizhawk`, 5 `unity`, 6 `godot`, 7 `video`, 8 `gif`, 9 `unityaudio`, 10 `videostream`,
11 `picture`.

`ImportPackage`:

- Refuses a zip with more than 20 000 entries, more than 8 GiB of data once extracted (counted from
  the headers first and again while extracting), or encrypted entries.
- Needs exactly one `LivelyInfo.json` at the top level (any letter case; it is renamed to
  `LivelyInfo.json`); two that differ only in case are refused. A
  zip whose `LivelyInfo.json` is one folder down (GitHub's "Download ZIP" puts everything in
  `<repository>-<branch>/`) is refused with a message that names that folder; zip the folder's
  contents instead (`cd WebGL-Fluid-Simulation-lively && zip -r ../fluid.zip .`).
- Extracts into a hidden work folder `library/wallpapers/.import-<id>`. An entry that would land
  outside it (`../…`, `/…`) fails the import. Symbolic links in the zip become plain files.
- Checks the extracted `LivelyInfo.json`: `Type` must be `video`, `gif`, `web`, `webaudio` or `url`;
  `app`, `unity`, `godot`, `bizhawk`, `unityaudio`, `videostream`, `picture` and unknown numbers are
  refused. For `url`, `FileName` must be an http(s) address without a user name or password
  (as for `AddUrl`). For the others, `IsAbsolutePath` must be false and `FileName` a relative path
  of a file in the package.
- Drops a `Thumbnail` or `Preview` that is not a file in the package, and uses the zip's file name
  when `Title` is empty; only then is `LivelyInfo.json` rewritten. A web wallpaper without a
  thumbnail gets one the first time it runs ([Thumbnails](#thumbnails-of-web-wallpapers)).
- Renames the work folder to its final name. On any failure, the work folder is removed.

Library scans skip hidden folders (names starting with `.`), so work folders never show as
wallpapers.

`ExportWallpaper` writes every file of the folder (subfolders included, symbolic links skipped) with
paths relative to the folder, to a hidden `.<name>.<id>.part` file next to `path`, and renames it to
`path` when complete. A wallpaper whose `LivelyInfo.json` names its file by an absolute path (upstream's
old auto-generated tiles) gets that file and a `LivelyProperties.json` beside it in the zip, and a
`LivelyInfo.json` that names them relatively (`IsAbsolutePath` false, thumbnail and preview by file
name); the folder's own `LivelyInfo.json` is not changed. Only `video` and `gif` wallpapers can be
exported that way: a `web` or `webaudio` wallpaper named by an absolute path is refused (`Failed`),
as its page needs files beside it that the export cannot know; import the page's folder with
`ImportWeb` first and export that.

`DeleteWallpaper` first renames the folder to a hidden `.delete-<id>` in the same library folder, so
that it can no longer be set or restored, then closes its players (`WallpaperChanged(display, "")`
for each), removes its layout entries and the `library/saveData/wpdata/<folder name>` copies of its
properties, deletes the renamed folder (a symbolic link loses the link only, its target is kept)
and sends `WallpaperDeleted(folder)`. Failures after the rename are logged and `WallpaperDeleted` is
still sent, as the wallpaper is gone from the library; a renamed folder that could not be removed is
removed at the next start. A `SetWallpaper` that was waiting for its turn while the folder was
deleted fails with `WallpaperNotFound`.

At start, once it owns its bus name, the daemon removes the `.import-*` and `.delete-*` folders that a
crash or a failed removal left directly in `library/wallpapers` and `library/saveData/wptmp`
(only those written before the start, so that its own new work is never touched; symbolic links
are removed, not followed). Each removal is logged in `daemon.log`. The copies of the properties are kept by folder name, so a wallpaper with the same folder name
in the other library folder loses its copies too.

The UI's Library page uses these methods: **Import…** and drag and drop send `.zip` files to
`ImportPackage` (dropped files and folders are imported like **Import…**, dropped `http(s)` text or
URIs with `AddUrl`). The context menu of a tile has **About** (title, author, description, licence,
contact, type and folder from `LivelyInfo.json`), **Set Wallpaper**, **Customise Wallpaper**,
**Open File Location** (`org.freedesktop.FileManager1.ShowItems` with the folder, or the file of an
absolute-path wallpaper; `xdg-open` on the folder when no file manager answers), **Export Lively
.zip…** (a save dialog; the default name is the folder name with `.zip`) and **Delete Wallpaper…**
(after a confirmation; the tile goes when `WallpaperDeleted` arrives).

## Single instance

- **Daemon:** owning `io.github.lively_linux.Daemon` is the lock. A second `lively-daemon` exits
  with code 2. Exit codes: 0 normal, 1 invalid arguments or session bus lost (also a failed
  `--install-user`/`--uninstall-user`), 2 already running, 3 no session bus.
- **UI:** owning `io.github.lively_linux.Lively` is the lock. A second `lively` calls
  `org.freedesktop.Application.Activate` on the first (forwarding `XDG_ACTIVATION_TOKEN` as
  `activation-token` and `DESKTOP_STARTUP_ID` as `desktop-startup-id` in `platform_data`) and exits
  with code 0. The first instance shows and activates its window, first handing the token of the
  call to the window manager (see "Raising the UI's window" under [Tray icon](#tray-icon)). With file arguments
  (`lively ~/Videos/rain.mp4`, paths, `file://` URIs or `http(s)://` addresses) the second instance
  calls `Open` with their URIs instead (`file://` for paths, addresses unchanged), and the first
  instance imports them: folders and `.html`/`.htm` files with `ImportWeb`, `.zip` files with
  `ImportPackage`, addresses with `AddUrl`, everything else with `ImportVideo`. The first instance imports its own arguments the
  same way once the daemon is reachable. Other URI schemes are ignored. Without a session bus the
  UI starts anyway, without single-instance handling and without wallpapers.
- **Closing the UI window:** with **Close to system tray** on (`CloseToTray`, the default) only
  the UI exits; `lively-daemon`, the wallpapers and the tray icon stay. With it off, the UI calls
  `Quit` as it exits (waiting at most 2 s for the reply), so the wallpapers and the tray icon go
  too; the layout is kept, and the wallpapers come back on the next start. Only the user's close
  counts: the title bar, Alt+F4 or the task bar (Avalonia's `WindowCloseReason.WindowClosing`).
  A crash of the UI, the UI's own exit on `Quitting`, and a close while the daemon is not
  reachable or its settings were never read leave the daemon running. The switch counts as the
  user last set it, also while its write is still on its way; the exit first waits at most 1 s
  for settings writes that are still pending. A write that failed does not count: the value
  before it does. `Quit` never starts a daemon that is gone (see `Quit` above).
- **Logout:** a logout through X11 session management closes the window as
  `WindowCloseReason.OSShutdown` and leaves the daemon running, until the session's end stops it.
  Where the session ends by asking each window to close, Avalonia reports `WindowClosing`, so with
  **Close to system tray** off the logout counts as the user's close and the UI calls `Quit`. That
  is harmless: the session ends anyway, and the layout is kept for the next login.
- **Logout and the daemon:** the systemd user manager outlives a logout, and so did an activated
  daemon before Phase 6.5's manual test fixes: it lost its compositor and still owned its bus name
  at the next login, so the autostart daemon exited (already running) and no wallpaper came back.
  The activated daemon now runs as the unit `io.github.lively_linux.Daemon.service`, which is
  `PartOf=graphical-session.target` ([Start-up](#start-up)): the logout stops it with SIGTERM, which
  keeps the layout, and the next login's daemon (autostart, activation or the UI) restores it. The
  autostart entry's daemon is stopped the same way on Plasma, whose xdg-autostart generator makes
  its unit part of the graphical session. A daemon that outlives its compositor anyway (a session
  without `graphical-session.target`, a daemon started by hand) starts the wallpapers again when a
  compositor answers on the same `WAYLAND_DISPLAY` ([Start-up](#start-up), "Compositor restart"),
  and keeps the bus name meanwhile.
- **Quitting the daemon:** on `Quitting` (`Quit` from any client, the tray's Quit, SIGTERM) an open
  UI exits too, whatever **Close to system tray** says; it never calls `Quit` back. A daemon that
  crashes sends nothing, nor does one from before Phase 6.5: the UI stays open with its pages
  disabled until a daemon runs again.

## Start-up

`lively-daemon --install-user` writes, for the current user:

| File | Purpose |
| --- | --- |
| `~/.local/share/dbus-1/services/io.github.lively_linux.Daemon.service` | D-Bus activation file: the session bus starts `lively-daemon` on demand. `SystemdService=` names the unit below; `Exec=` is for a bus that starts services itself (`dbus-run-session`). |
| `~/.local/share/systemd/user/io.github.lively_linux.Daemon.service` | systemd user unit for the activated daemon: `PartOf=` and `After=graphical-session.target`, `Type=dbus` with `BusName=io.github.lively_linux.Daemon`, `KillMode=mixed` (SIGTERM to the daemon only; it closes its players itself), `ExecStart=` in systemd's quoting (`%%`, and `$$` in the arguments: systemd substitutes no variables in the program's path). It has no `[Install]` section: only activation starts it. |
| `~/.local/share/icons/hicolor/256x256/apps/io.github.lively_linux.Lively.png` | The icon in the user's icon theme, which the tray icon names. |
| `~/.local/share/applications/io.github.lively_linux.Lively.desktop` | Application launcher for the UI (`Exec=… %U`, video MIME types, icon from the build's `data/` folder). Only written when `lively` is in the same folder as the daemon. |

When the `Startup` setting is true it also rewrites the autostart entry (below) for this build.
It then runs `systemctl --user daemon-reload` and asks the bus to reload its configuration, so
activation works at once. The reload of the user manager is skipped, with a message, when
systemctl is not on PATH or when the manager does not read units from the folder written (its
`UnitPath` property, `systemctl --user show -p UnitPath`, does not list it, for example for an
install into a temporary `$XDG_DATA_HOME`); a failure is reported and is not fatal.
`$XDG_DATA_HOME` and `$XDG_CONFIG_HOME` replace `~/.local/share` and `~/.config` when set.
`lively-daemon --uninstall-user` removes these files and the autostart entry, and reloads the same
way. Both commands are idempotent and need no running daemon. `Exec=` is the apphost of the build
that ran the command (or `dotnet <dll>` with an absolute `dotnet` when there is no executable
apphost): run it again after building into another folder (Debug/Release, another checkout). A
running daemon keeps running the old build until it exits (`Quit`).

An install from before Phase 6.5's manual test fixes has no unit and an activation file without
`SystemdService=`: run `lively-daemon --install-user` again from the UI's build folder
(`src/lively/lively/bin/<configuration>/net10.0/`), so the launcher is written too, and `Quit` the
running daemon.

- **UI start:** when the daemon name has no owner, the UI calls `StartServiceByName` and waits up
  to 10 s for the name. When it has one, the UI asks it `GetStopping` at its unique name (which the
  bus never activates). A daemon that is stopping, for example right after the window was closed
  with **Close to system tray** off, still owns the name while it closes its players; the UI waits
  up to 15 s for the name to go, then starts a daemon as above (when it does not go, its pages say
  that `lively-daemon` could not be started). A daemon whose stop ends while it is asked answers
  with an error instead: `UnknownMethod` once its Core1 object is gone, or `NoReply` from the bus
  when its connection closes first. After an error the UI checks the name: when the daemon no
  longer owns it, the UI starts one as above; when it still does, it counts as running (a daemon
  from before Phase 6.5). Only one daemon owns the name at a time, so two never share the displays
  or the web players' profiles.
- **Activated daemon:** on a bus with systemd activation (dbus-broker on Fedora, or dbus-daemon
  started by systemd) it runs as the unit `io.github.lively_linux.Daemon.service`, named by
  `SystemdService=`; an older activation file without it gave a transient unit named like
  `dbus-:1.2-io.github.lively_linux.Daemon@0.service`, which a logout did not stop. It is not a
  child of the UI: closing the UI's terminal does not stop it, and closing the UI stops it only
  with **Close to system tray** off ([Single instance](#single-instance)). Its console output goes
  to the journal (`journalctl --user -f -u io.github.lively_linux.Daemon`); `daemon.log` is written
  as usual. `systemctl --user status io.github.lively_linux.Daemon` shows it, and
  `systemctl --user stop io.github.lively_linux.Daemon` stops it like `Quit`.
- **Graphical session:** the unit is `PartOf=graphical-session.target`, so it stops (SIGTERM) when
  the target does, at logout, and `After=` it, so a start at login waits for the target's start
  job. Neither makes it need the target: where `graphical-session.target` is never active (some
  compositors start no systemd session), the unit starts all the same, but is not stopped at
  logout either.
- **Environment:** an activated daemon gets the environment of the systemd user manager
  (`systemctl --user show-environment`), not that of the UI. It needs `WAYLAND_DISPLAY`,
  `XDG_SESSION_TYPE` and `XDG_CURRENT_DESKTOP` (Plasma exports them), and finds `ffmpeg`/`ffprobe`
  through that `PATH`. When they are missing:
  `dbus-update-activation-environment --systemd WAYLAND_DISPLAY XDG_SESSION_TYPE XDG_CURRENT_DESKTOP`.
- **Fallback spawn:** without an activation file (`org.freedesktop.DBus.Error.ServiceUnknown`), or
  when activation fails (for example a stale `Exec=`), the UI starts `lively-daemon` from its own
  directory. That daemon inherits the UI's process group and terminal, so Ctrl+C in that terminal
  stops both.
- **Login:** the daemon writes `~/.config/autostart/io.github.lively_linux.Daemon.desktop` when the
  `Startup` setting is true and removes it when false, at start and on every settings change.
  The entry starts `lively-daemon` directly (not through the unit), which restores the layout and
  shows the tray icon; no window opens. On Plasma the xdg-autostart generator runs it as
  `app-io.github.lively_linux.Daemon@autostart.service`, which is part of the graphical session too.
  The UI's Settings page has a **Start at login** switch for it; `SetSettings` works too (example
  below).
- **Compositor restart:** when the compositor goes away, the players exit (Qt's "The Wayland
  connection broke", mpv's lost connection, "output … was removed"), and their layout entries stay.
  The Wayland display manager keeps a connection of its own open, never used, and checks it at
  every poll (5 s): a compositor that exits closes it. That is needed because a plain connect
  cannot tell: KWin's wrapper (`kwin_wayland_wrapper`) keeps the socket through a KWin restart, so
  enumerating during or after one works and gives the same displays. After the watch's connection
  was closed, or after an enumeration failed (no compositor), the first enumeration that works
  raises the displays-changed event even when the displays are the same, and the restore starts
  every layout entry without a player, paused when the user's pause or a power rule says so. The
  event can come before the dying players' exits are handled, while they are still listed, so an
  unexpected exit also refreshes the displays at once and restores the wallpapers when the
  compositor changed since that player started. A player that crashes while its compositor is
  fine stays stopped, as before: no restart loop. The one exception is bounded: a player that
  survived a compositor restart (it reconnected, or it connected to the new compositor before the
  poll noticed the restart) still counts as started under the old compositor, so its first own
  crash after that is restarted once, with a second error; its replacement then counts as started
  under the new one. Telling survivors from players that are still dying when the displays-changed
  event is handled would only be a guess. A compositor that never comes back (a logout
  without `graphical-session.target`) is polled on quietly, logged as an error once.

## Tray icon

`lively-daemon` shows an icon in the system tray whenever it runs (the `ShowTrayIcon` setting is not
used since Phase 6.5), as a
[StatusNotifierItem](https://www.freedesktop.org/wiki/Specifications/StatusNotifierItem/) with a
[dbusmenu](../src/lively/lively.Ipc/dbus-xml/com.canonical.dbusmenu.xml) menu, served on the
daemon's own bus connection (`lively.Core/Tray`):

| What | Value |
| --- | --- |
| Item | `/StatusNotifierItem`, `org.kde.StatusNotifierItem`: `Category` `ApplicationStatus`, `Id` `io.github.lively_linux.Lively`, `Title` `Lively Wallpaper`, `Status` `Active`, `IconName` `io.github.lively_linux.Lively`, `IconThemePath` the build's `icons/` folder, `ItemIsMenu` false, `Menu` `/MenuBar`, `ToolTip` "Lively Wallpaper" with "Wallpapers paused" (the user's pause), "Paused: on battery", "Paused: power saver" or "Paused: on battery, power saver" ([Power rules](#power-rules)), "Wallpapers playing" or "No wallpaper set", the first that applies |
| Menu | `/MenuBar`, `com.canonical.dbusmenu` version 3 |
| Bus name | `org.kde.StatusNotifierItem-<pid>-<n>`, a new `<n>` each time the icon is shown |
| Watcher | `org.kde.StatusNotifierWatcher` at `/StatusNotifierWatcher` (a kded6 module in Plasma 6) |

- **Start:** the first show and registration run in the background, so a tray that is slow to
  answer (registration waits up to 5 s) does not hold up the daemon's start or the wallpapers.
- **Registration:** showing the icon exports both objects, takes the bus name and calls
  `RegisterStatusNotifierItem` with that name. The daemon follows the watcher's name and registers
  again whenever it gets a new owner. In Plasma 6 the watcher is a module of kded6, so that happens
  when kded6 restarts (`systemctl --user restart plasma-kded6.service`, or a new login); a
  plasmashell restart leaves the watcher and its list alone, and the restarted tray reads the list
  again. Without a watcher the daemon logs that once at start and waits; it works the same without
  a tray.
- **Hiding:** a watcher forgets an item only when the item's bus name loses its owner; the daemon's
  connection and `io.github.lively_linux.Daemon` stay. That is why the item has a name of its own:
  when the daemon stops, it releases that name and removes both objects first, so the icon goes at
  once. (Each show takes a new name; the code that showed and hid the icon with `ShowTrayIcon` is
  kept, commented out, for when the setting comes back.)
- **Icon:** `IconName` is found in the icon theme once `--install-user` put the PNG into
  `~/.local/share/icons/hicolor/256x256/apps`; builds that are not installed have the same PNG in
  `<build>/icons/hicolor/256x256/apps`, which `IconThemePath` points at. There is no `IconPixmap`.
- **Left click** (`Activate`) and **Open Lively:** when the UI owns `io.github.lively_linux.Lively`,
  the daemon calls `org.freedesktop.Application.Activate` on it, with the XDG activation token that
  Plasma sent first (`ProvideXdgActivationToken`) as `activation-token`; the item handles its calls
  one at a time in the order they came, so `Activate` always finds the token sent just before it.
  Otherwise it starts the UI, found in this order: `lively` next to `lively-daemon` (the UI's build
  folder holds both); the program of the installed launcher `io.github.lively_linux.Lively.desktop`
  in `$XDG_DATA_HOME/applications`, then in each `$XDG_DATA_DIRS/applications` (default
  `/usr/local/share:/usr/share`), when that program exists and is executable (its `Exec=` read per
  the Desktop Entry spec: string escapes, then quoting, field codes such as `%U` dropped, `%%` a
  `%`); `lively` on PATH. The launcher is what finds the UI for a daemon in its own build folder
  (`lively.Daemon/bin/…`, which the activation file or the autostart entry can name). It starts the
  UI with the token as `XDG_ACTIVATION_TOKEN`, and without the daemon's `DESKTOP_STARTUP_ID` and the
  variables systemd set for the daemon's unit (`INVOCATION_ID`, `JOURNAL_STREAM`, `SYSTEMD_EXEC_PID`,
  `MEMORY_PRESSURE_WATCH`, `MEMORY_PRESSURE_WRITE`). A daemon that runs as a systemd unit (D-Bus
  activation, autostart) starts it through `systemd-run --user --scope`, so the UI does not end with
  the daemon's unit. systemd-run becomes the UI, so a non-zero exit within 2 s is taken as
  systemd-run failing: the daemon logs it and starts the UI directly. Without systemd-run on PATH
  it starts the UI directly and warns that quitting the daemon ends the UI too. When no UI is
  found, or starting it fails, the daemon logs it and shows a desktop notification
  (`org.freedesktop.Notifications.Notify`: app name "Lively Wallpaper", icon
  `io.github.lively_linux.Lively`, summary "Cannot open Lively", and a body that says to run
  `lively-daemon --install-user` from the UI's build folder, with `&`, `<` and `>` escaped as servers
  with `body-markup`, such as Plasma, read the body as markup); without a notification server that
  failure is only logged. Middle click,
  `ContextMenu` and the wheel do nothing; the tray shows the menu itself.
- **Menu:** the ids never change; labels and the enabled state follow the wallpapers, and the
  daemon sends `ItemsPropertiesUpdated` for the entries that changed (and `NewToolTip`) when the
  wallpapers pause, resume, start or close. `GetLayout` always has revision 1;
  `GetGroupProperties` with no ids returns every item. **Pause wallpapers** / **Resume wallpapers**
  is the user's pause (`SetPaused`); the power rules only change the tooltip (`NewToolTip`), and
  Resume does not play wallpapers that a power rule pauses.
- **Raising the UI's window:** the UI runs on X11 (XWayland under Plasma's Wayland session), and
  Avalonia does not pass on activation tokens. The UI does it itself, following the X11
  startup-notification specification: for an `Activate` or `Open` whose `platform_data` has an
  `activation-token` (else a `desktop-startup-id`), it sets that token as the window's
  `_NET_STARTUP_ID` and broadcasts `remove: ID="<token>"` (`_NET_STARTUP_INFO_BEGIN` /
  `_NET_STARTUP_INFO`) before it activates the window. A UI started with `XDG_ACTIVATION_TOKEN`
  (else `DESKTOP_STARTUP_ID`) sets the token on its first window before it is mapped, sends the
  `remove` message once it is open, and takes both variables out of its environment. Anything that
  fails (no X11 window, no display, no libX11) only means the token is not passed on. Whether KWin
  honours an XDG activation token given to an XWayland window this way is not verified.

  | Id | Label | Action |
  | --- | --- | --- |
  | 0 | (root, `children-display` `submenu`) | |
  | 1 | Open Lively | as a left click |
  | 2 | Pause wallpapers / Resume wallpapers | `SetPaused` with the other state |
  | 3 | Close all wallpapers (disabled while none runs) | `CloseAllWallpapers` |
  | 4 | (separator, `type` `separator`) | |
  | 5 | Quit | `Quit` (an open UI exits too) |

```bash
P=$(busctl --user status io.github.lively_linux.Daemon | sed -n 's/^PID=//p')
N=$(busctl --user list | grep -o "org.kde.StatusNotifierItem-$P-[0-9]*")   # the daemon's item, not another app's
busctl --user introspect $N /StatusNotifierItem org.kde.StatusNotifierItem
busctl --user get-property $N /StatusNotifierItem org.kde.StatusNotifierItem ToolTip
# (sa(iiay)ss) "" 0 "Lively Wallpaper" "No wallpaper set"
busctl --user introspect $N /MenuBar com.canonical.dbusmenu
busctl --user call -- $N /MenuBar com.canonical.dbusmenu GetLayout iias 0 -1 1 label
# u(ia{sv}av) 1 0 0 5 (ia{sv}av) 1 1 "label" s "Open Lively" 0 (ia{sv}av) 2 1 "label" s "Pause wallpapers" 0
#   (ia{sv}av) 3 1 "label" s "Close all wallpapers" 0 (ia{sv}av) 4 0 0 (ia{sv}av) 5 1 "label" s "Quit" 0
busctl --user call $N /MenuBar com.canonical.dbusmenu Event isvu 2 clicked i 0 0   # Pause wallpapers
busctl --user call $N /StatusNotifierItem org.kde.StatusNotifierItem Activate ii 0 0   # open the UI
busctl --user call org.kde.StatusNotifierWatcher /StatusNotifierWatcher org.freedesktop.DBus.Properties \
    Get ss org.kde.StatusNotifierWatcher RegisteredStatusNotifierItems   # Plasma lists "<name>/StatusNotifierItem"
```

## Power rules

`lively-daemon` pauses every wallpaper while the computer runs on battery (`PauseOnBattery`) and
while the power-saver power profile is active (`PauseInPowerSaver`). Both settings are off by
default. The UI's Settings page has them under **Power**; `SetSettings` works too. The action is
pause only (`cmd_suspend`): the players keep running.

| What | Service on the system bus |
| --- | --- |
| On battery | `OnBattery` of `org.freedesktop.UPower` at `/org/freedesktop/UPower` ([XML](../src/lively/lively.Ipc/dbus-xml/org.freedesktop.UPower.xml)), owned by upowerd |
| Power-saver mode | `ActiveProfile` is `power-saver`, of `org.freedesktop.UPower.PowerProfiles` at `/org/freedesktop/UPower/PowerProfiles` ([XML](../src/lively/lively.Ipc/dbus-xml/org.freedesktop.UPower.PowerProfiles.xml)), owned by power-profiles-daemon 0.20 and later or tuned-ppd |
| Power-saver mode, older name | while `org.freedesktop.UPower.PowerProfiles` has no owner: `ActiveProfile` of `net.hadess.PowerProfiles` at `/net/hadess/PowerProfiles` ([XML](../src/lively/lively.Ipc/dbus-xml/net.hadess.PowerProfiles.xml)), power-profiles-daemon before 0.20 |

- **Automatic pause reasons:** each rule that applies is a reason, `battery` or `power-saver`
  (`GetAutoPause`, `AutoPauseChanged`). They are kept apart from the user's pause (`SetPaused`,
  `GetPaused`, `PausedChanged`, the tray's Pause/Resume and the Library page's button): the
  wallpapers are paused while the user paused them or any reason is active, and play again only
  when neither is. A rule never changes `GetPaused`, so a user's pause outlives the reasons, and
  Resume while on battery leaves the wallpapers paused until the reason is over. Wallpapers started
  while a reason is active start paused.
- **Following the services:** the daemon opens a connection of its own to the system bus. It follows
  each name's `NameOwnerChanged` and the `PropertiesChanged` signals that the name's owner sends
  (signals from other connections are ignored), and reads the property with
  `org.freedesktop.DBus.Properties.Get` at start, whenever a name gets a new owner, and when a
  signal names it as invalidated without its value. The state changes only once such a read is
  back. A service
  that is not on the bus counts as not on battery or not in power-saver mode; that is logged once
  at start, and the daemon picks the service up when it starts later. No service is ever started.
- **Settings:** a changed setting applies at once, also while on battery or in power-saver mode.
- **Start:** the power rules start in the background; the restore of the wallpaper layout waits for
  their first state (at most 10 s), so wallpapers restored on battery start paused. Without a system
  bus the daemon logs a warning and runs without power rules.
- **Shown:** the tray icon's tooltip says "Paused: on battery", "Paused: power saver" or both when a
  reason is active and the user has not paused the wallpapers; the Library page shows "Paused while
  on battery", "Paused while in power-saver mode" or both next to its pause button.
- **Logs:** `daemon.log` has the power state as read (`Power: on battery, not in power-saver mode.`)
  and every change of the reasons (`Pausing the wallpapers: on battery.`, `No power rule pauses the
  wallpapers any more.`).

```bash
busctl --system get-property org.freedesktop.UPower /org/freedesktop/UPower org.freedesktop.UPower OnBattery
# b false
busctl --system get-property org.freedesktop.UPower.PowerProfiles /org/freedesktop/UPower/PowerProfiles \
    org.freedesktop.UPower.PowerProfiles ActiveProfile
# s "balanced"
busctl --system set-property org.freedesktop.UPower.PowerProfiles /org/freedesktop/UPower/PowerProfiles \
    org.freedesktop.UPower.PowerProfiles ActiveProfile s power-saver   # or powerprofilesctl set power-saver
D="io.github.lively_linux.Daemon /io/github/lively_linux/Core io.github.lively_linux.Core1"
busctl --user call $D GetAutoPause
# as 1 "power-saver"
busctl --user call $D GetPaused
# b false
busctl --user monitor --match "type='signal',sender='io.github.lively_linux.Daemon',member='AutoPauseChanged'"
```

## Examples with busctl

```bash
D="io.github.lively_linux.Daemon /io/github/lively_linux/Core io.github.lively_linux.Core1"
busctl --user introspect io.github.lively_linux.Daemon /io/github/lively_linux/Core
busctl --user call $D GetDisplays
# a(ss(iiii)db) 3 "DP-1" "Dell Inc. DELL E2726DS" 0 0 2560 1440 1 false "DP-3" ... true "DP-2" ...
busctl --user call $D SetWallpaper ss ~/.local/share/lively-wallpaper/library/wallpapers/sample DP-1
busctl --user call $D SetWallpaper ss ~/.local/share/lively-wallpaper/library/wallpapers/sample ""   # primary (DP-3 here)
busctl --user call $D GetWallpapers
# a(ss) 1 "DP-1" "/home/user/.local/share/lively-wallpaper/library/wallpapers/sample"
busctl --user call $D CloseWallpaper s DP-1
busctl --user call $D SetWallpaper ss ~/.local/share/lively-wallpaper/library/wallpapers/aurora span   # all displays, web only
busctl --user call $D CloseWallpaper s span
busctl --user call $D GetSettings
# SetSettings replaces every setting: the ones left out get their defaults (volume 0, previews and close to
# tray on, power rules off)
busctl --user call $D SetSettings s '{"Startup":true,"WallpaperVolume":0}'   # autostart at login, muted, the rest default
# change one setting and keep the others (needs jq)
S=$(busctl --user --json=short call $D GetSettings | jq -c '.data[0] | fromjson | .Language = "de-DE"')
busctl --user call $D SetSettings s "$S"
busctl --user monitor --match "type='signal',sender='io.github.lively_linux.Daemon',member='SettingsChanged'"
#   … Member=SettingsChanged
#   STRING "{"AppVersion":"1.0.0.0","Language":"en-US","Startup":true,"IsFirstRun":false,"WallpaperVolume":0,"AnimatedPreviews":true,"ShowTrayIcon":true,"CloseToTray":true,"PauseOnBattery":false,"PauseInPowerSaver":false}";
busctl --user call $D SetPaused b true
busctl --user call $D GetPaused
# b true
busctl --user call $D GetAutoPause   # the power rules' reasons, apart from the user's pause
# as 0
busctl --user call $D ImportVideo s ~/Videos/rain.mp4
# s "/home/user/.local/share/lively-wallpaper/library/wallpapers/rain"
busctl --user call $D ImportWeb s ~/pages/aurora.html
busctl --user call $D AddUrl s https://webglsamples.org/aquarium/aquarium.html
# s "/home/user/.local/share/lively-wallpaper/library/wallpapers/webglsamples-org-aquarium-aquarium-html"
busctl --user --timeout=300 call $D ImportPackage s ~/Downloads/fluid.zip
# s "/home/user/.local/share/lively-wallpaper/library/wallpapers/fluid-simulation"
busctl --user --timeout=300 call $D ExportWallpaper ss ~/.local/share/lively-wallpaper/library/wallpapers/rain ~/rain.zip
busctl --user call $D DeleteWallpaper s ~/.local/share/lively-wallpaper/library/wallpapers/rain
busctl --user call $D Quit                                   # sends Quitting; an open UI exits too
busctl --user call $D GetStopping                            # b true while the daemon stops
busctl --user monitor io.github.lively_linux.Daemon          # watch calls and signals
busctl --user call org.freedesktop.DBus /org/freedesktop/DBus org.freedesktop.DBus \
    StartServiceByName su io.github.lively_linux.Daemon 0      # u 1 = started, u 2 = already running
busctl --user status io.github.lively_linux.Daemon           # shows the unit of an activated daemon
```

## Player protocol

Ported from upstream Lively so that wallpapers' JavaScript API and `LivelyProperties.json`
controls keep their message names.

### Launch

The core starts the player with `ProcessStartInfo.ArgumentList` (no shell), as the apphost next
to the daemon, else `dotnet <player>.dll`:

| Argument | Example |
| --- | --- |
| `--wallpaper-url <path or url>` | `/home/user/.../video.mp4` |
| `--wallpaper-type <WallpaperType name>` | `video` |
| `--wallpaper-display <output name>` | `DP-1` |
| `--wallpaper-geometry <W>x<H>` | `2560x1440` (logical size) |
| `--wallpaper-volume <0-100>` | `0` (the `WallpaperVolume` setting; 0 mutes) |
| backend arguments (Wayland only) | `--wallpaper-backend wayland --wallpaper-output DP-1 --wallpaper-desktop kde` |
| `--wallpaper-span <name>,<name>,…` (`lively-player-web`, span wallpaper, Wayland only; replaces `--wallpaper-output`) | `DP-1,DP-3,DP-2` |
| `--mpv-log <path>` (`lively-player-mpv`) | `~/.local/state/lively-wallpaper/logs/player-mpv-DP-1.log` |
| `--dummy-log <path>` (`lively-player-dummy`) | `~/.local/state/lively-wallpaper/logs/player-dummy-DP-1.log` |
| `--web-log <path>` (`lively-player-web`) | `~/.local/state/lively-wallpaper/logs/player-web-DP-1.log` |
| `--web-profile <dir>` (`lively-player-web`) | `~/.cache/lively-wallpaper/WebEngine/DP-1` (one per display) |
| `--wallpaper-property <path>` (`lively-player-web`, when the wallpaper has a `LivelyProperties.json`) | the display's copy ([below](#the-users-copy)) |
| `--wallpaper-pause-event [true\|false]` (`lively-player-web`, from the wallpaper's `Arguments`) | `true` (no value is true; also `1`/`0`) |
| `--wallpaper-audio [true\|false]` (`lively-player-web`, from the wallpaper's `Arguments`, or added by the core for type `webaudio`) | `true` (no value is true; also `1`/`0`) |
| `--wallpaper-system-nowplaying [true\|false]` (`lively-player-web`, from the wallpaper's `Arguments`: `--system-nowplaying`) | `true` (no value is true; also `1`/`0`) |

For `url` wallpapers `--wallpaper-url` is the address; for other types an absolute path.

For a [span](#core1-methods-and-signals) wallpaper the core passes `--wallpaper-display span`,
`--wallpaper-geometry` of the bounding box (`7040x1440`, logical) and the backend arguments with
every display in `GetDisplays` order and no `--wallpaper-output`
(`--wallpaper-backend wayland --wallpaper-span DP-1,DP-3,DP-2 --wallpaper-desktop kde`). The log,
profile and property paths use `span`: `player-web-span.log`, `WebEngine/span`,
`wpdata/<wallpaper folder name>/span/LivelyProperties.json`.

The free-text `Arguments` of the wallpaper's `LivelyInfo.json` are passed too, as upstream does:
each `--name` becomes `--wallpaper-name` (`"--audio --pause-event true"` gives
`--wallpaper-audio --wallpaper-pause-event true`), a word without `--` is kept only as the value
right after a kept option, and the names the core sets itself (`url`, `type`, `display`,
`geometry`, `volume`, `backend`, `output`, `desktop`, `property`, `span`) are dropped with their value.
They come first, so the core's own options (later on the command line) win. For a `webaudio`
wallpaper the core appends `--wallpaper-audio true` unless its `Arguments` already pass `--audio`.
What the known ones do: [Wallpaper options](#wallpaper-options).

Players must ignore `--wallpaper-*` arguments they do not know (`lively-player-dummy` ignores
`--wallpaper-span`). For tests the dummy player also takes `--dummy-load-delay <ms>`,
`--dummy-hang` and `--dummy-fail`.

### Messages

- UTF-8 without BOM, one compact JSON object per line (`\n`).
- Core → player on **stdin**, player → core on **stdout**. **stderr** is free text that the core
  logs as warnings.
- `Type` comes first and is an **integer**: `{"Type":7}` is a suspend command,
  `{"Type":2,"Success":true}` reports a loaded wallpaper. Readers also accept the enum name.

| Type | Name | Direction | Fields |
| --- | --- | --- | --- |
| 0 | `msg_hwnd` | — | (Windows only, unused) |
| 1 | `msg_console` | player → core | `Message`, `Category` (0 log, 1 error, 2 console) |
| 2 | `msg_wploaded` | player → core | `Success` |
| 3 | `msg_screenshot` | player → core | `FileName`, `Success` |
| 4 | `cmd_reload` | core → player | |
| 5 | `cmd_close` | core → player | |
| 6 | `cmd_screenshot` | core → player | `Format`, `FilePath`, `Delay`, `Width` ([below](#screenshots)) |
| 7 | `cmd_suspend` | core → player | |
| 8 | `cmd_resume` | core → player | |
| 9 | `cmd_volume` | core → player | `Volume` (0-100) |
| 10 | `lsp_perfcntr` | core → player | (not planned) |
| 11 | `lsp_nowplaying` | core → player | `Info`: the track, an object with the `NowPlayingInfo` fields, or `null` when nothing plays ([Now playing](#now-playing)). Upstream's Windows player read the media session itself; here the core reads MPRIS and sends it |
| 12 | `lp_slider` | core → player | `Name`, `Value` (number), `Step` |
| 13 | `lp_textbox` | core → player | `Name`, `Value` (string) |
| 14 | `lp_dropdown` | core → player | `Name`, `Value` (int, item index) |
| 15 | `lp_fdropdown` | core → player | `Name`, `Value` (string): `folder/file`, built by the core from the control's `folder` and the chosen file; empty or missing means none |
| 16 | `lp_button` | core → player | `Name`, `IsDefault`: `false` for a press; `true` (with `Name` `lively_default_settings_reload`) means restore default |
| 17 | `lp_cpicker` | core → player | `Name`, `Value` (string, `#RRGGBB`) |
| 18 | `lp_chekbox` | core → player | `Name`, `Value` (bool) |
| 19 | `lp_dropdown_scaler` | core → player | `Name`, `Value` (int, item index) |

The core sends `cmd_close` (close), `cmd_suspend` and `cmd_resume` (`SetPaused`, and
`cmd_suspend` after a load while paused), `cmd_volume` (a changed `WallpaperVolume`),
`cmd_screenshot` (the thumbnail of a web wallpaper), `lsp_nowplaying` (to wallpapers that ask for
it) and the `lp_*` commands (`SetWallpaperProperty`, `ResetWallpaperProperties`). `cmd_reload`
and a mute (`cmd_volume` 0, remembering the previous volume) exist in `IWallpaperPlayer` but nothing in the core calls them yet.
`lively-player-mpv` handles `cmd_close`, `cmd_suspend`, `cmd_resume`, `cmd_volume` and
`cmd_reload` and logs the others; `lively-player-web` handles those, `cmd_screenshot`, the
`lp_*` commands (each becomes a `livelyPropertyListener(name, value)` call in the page, see
[LivelyProperties and the JavaScript API](#livelyproperties-and-the-javascript-api)) and
`lsp_nowplaying` (a `livelyCurrentTrack` call, see [Now playing](#now-playing));
`lively-player-dummy` logs every command and exits on `cmd_close`. Players echo each command as
`msg_console` `received <name>`.

From the player the core reads `msg_wploaded` (the handshake), `msg_console` (logged; category 1 as
an error) and `msg_screenshot` (thumbnails).

### Screenshots

`cmd_screenshot` asks for a picture of what the wallpaper shows:

```
< {"Type":6,"Format":0,"FilePath":"/home/user/.local/share/lively-wallpaper/library/wallpapers/aurora/thumbnail.jpg","Delay":3000,"Width":480}
> {"Type":3,"FileName":"thumbnail.jpg","Success":true}
```

- `Format`: 0 `jpeg`, 1 `png`, 2 `bmp` (the name is accepted too).
- `FilePath`: absolute; the folder exists, the player creates no directories and replaces an
  existing file.
- `Delay`: milliseconds to wait before the capture.
- `Width`: scale the picture down to this many pixels wide, keeping the aspect ratio, never up.
  0 or missing means the native size. Not in upstream; left out of the JSON when 0.
- The answer `msg_screenshot` carries the file name only. `Success:false` means there is no
  picture (grab, encoding or write failed, invalid fields, or the request was replaced by a newer
  one). Not answering is allowed.

### Thumbnails of web wallpapers

When a `web`, `webaudio` or `url` wallpaper from the library's `wallpapers` folder has loaded and
its `LivelyInfo.json` names no thumbnail that exists, the core sends the request above (JPEG,
`<folder>/thumbnail.jpg`, 3000 ms, 480 pixels). While the wallpapers are paused it waits for the
resume. On `Success:true` with a non-empty file it sets `"Thumbnail": "thumbnail.jpg"` in
`LivelyInfo.json` (only that field; written to a temporary file and renamed) and sends
`WallpaperUpdated(folder)`. There is at most one request per folder (the same wallpaper on two
displays is asked once) and each player is asked once; an answer after the wallpaper was closed or
replaced is ignored. A failed or unanswered request is not repeated until the wallpaper starts
again.

The thumbnail of a [span](#core1-methods-and-signals) wallpaper is the whole page across all
displays, a panorama: 480x98 for a 7040x1440 span.

### Lifetime

1. **Handshake:** the player sends `msg_wploaded {"Success":true}` once the wallpaper is visible
   (`lively-player-web`: for a `url` wallpaper as soon as its surface is shown, see below).
   The core waits 15 s. On a timeout, `Success:false` or an early exit, the core kills the process
   tree and `SetWallpaper` fails with `PlayerFailed`.
2. **Close:** the core sends `cmd_close`, closes stdin, waits 3 s, then kills the process tree.
3. **stdin EOF rule:** every player must exit when stdin reaches end of file. This is how players
   die with the daemon, even on `SIGKILL` (.NET cannot set `PR_SET_PDEATHSIG`). Players also exit
   cleanly on `SIGTERM` and `SIGINT`.
4. An unexpected exit removes the player, sends `WallpaperChanged(display, "")` and
   `Error(display, message)`, and keeps the layout entry, so the next restore tries again.

### Example transcript

```
$ lively-player-dummy --wallpaper-url /w/video.mp4 --wallpaper-type video \
      --wallpaper-display DP-1 --wallpaper-geometry 2560x1440 --wallpaper-volume 0
> {"Type":1,"Message":"started --wallpaper-url /w/video.mp4 ...","Category":0}
> {"Type":2,"Success":true}
< {"Type":7}
> {"Type":1,"Message":"received cmd_suspend","Category":0}
< {"Type":9,"Volume":40}
> {"Type":1,"Message":"received cmd_volume","Category":0}
< {"Type":5}
> {"Type":1,"Message":"received cmd_close","Category":0}
(exit 0)
```

`<` is stdin (core → player), `>` is stdout (player → core). `lively-player-mpv` answers the same
way (`started …`, `received cmd_suspend`, …).

## LivelyProperties and the JavaScript API

A Lively web wallpaper can ship a `LivelyProperties.json` next to its page: named controls
(slider, dropdown, color, …) whose values the page receives through upstream's JavaScript entry
points. This works for local `web` and `webaudio` wallpapers in `lively-player-web`; `url`
wallpapers have no properties.

### The user's copy

The wallpaper's own file is never written. The core keeps one copy per wallpaper and display:

```
~/.local/share/lively-wallpaper/library/saveData/wpdata/<wallpaper folder name>/<display>/LivelyProperties.json
```

- It is created from the wallpaper's file when missing. The copy is always written in normalised
  form (Newtonsoft's indented output), never as the wallpaper's raw text: the player parses it
  strictly with `QJsonDocument`, and upstream files may contain trailing commas or comments.
- Otherwise it is merged with the wallpaper's file when a web wallpaper starts and on every
  properties call: controls added or removed by the wallpaper follow it, a saved value is kept when
  the control still exists with the same type and still accepts the value, and an unreadable copy
  is replaced. The copy is rewritten only when its text differs from the normalised merge, so a
  copy not yet in normalised form is rewritten once.
- Writes go to a temporary file that is renamed over the copy.
- A [span](#core1-methods-and-signals) wallpaper has a copy of its own, with `span` as the display.
- When the wallpaper's file is invalid the player gets no `--wallpaper-property` and the page
  keeps its own defaults (a warning in `daemon.log`).

### Value types

`type` is matched without regard to case.

| `type` | `SetWallpaperProperty` value | Message | The page gets |
| --- | --- | --- | --- |
| `slider` | a number, clamped to `min`..`max` | `lp_slider` | a number |
| `dropdown` | an item index (integer) | `lp_dropdown` | an integer |
| `scalerDropdown` | an item index (integer) | `lp_dropdown_scaler` | an integer |
| `checkbox` | `true` or `false` | `lp_chekbox` | a bool |
| `color` | `"#RRGGBB"` | `lp_cpicker` | a string |
| `textbox` | a string (at most 4096 characters) | `lp_textbox` | a string |
| `folderDropdown` | a file name directly in the control's `folder` (inside the wallpaper folder) that matches its `filter` | `lp_fdropdown` | `"folder/file"`, or `null` for none |
| `button` | `null` (a press; nothing is saved) | `lp_button` | `true`, on a press only |
| `label`, unknown types | refused (`InvalidProperty`) | — | nothing |

### What the page receives

All calls go to the page's main world on the main frame (iframes get nothing). Each is run as
`(function(){if(typeof F==='function')F(args);})()` with JSON-encoded arguments, so a page without
the function is not disturbed.

- **Restore at load:** after every successful load of the page (also a reload; the first one
  before the player reports `msg_wploaded`), the player reads the file named by `--wallpaper-property` and
  calls `livelyPropertyListener(name, value)` once per control, in file order, with the types
  above. Buttons, labels, unknown types and values of the wrong JSON type are skipped; a
  `folderDropdown` whose file is missing gets `null`. The log gets
  `properties: restored N from <path>`. An unreadable or invalid file is reported as
  `properties: <reason>` (`msg_console` category 1) and the page keeps its defaults.
- **Changes:** each `lp_*` command becomes one `livelyPropertyListener(name, value)`; a button
  press is `livelyPropertyListener(name, true)`. An `lp_button` with `IsDefault:true` makes the
  player read the file again (the core has just reset it) and repeat the restore. A command with a
  missing `Name` or a value of the wrong type is answered with `invalid <message>: …`
  (`msg_console` category 1).
- **Pause event:** with `--wallpaper-pause-event` the page gets
  `livelyWallpaperPlaybackChanged('{"IsPaused":true}')` on `cmd_suspend`, before it is frozen, and
  `livelyWallpaperPlaybackChanged('{"IsPaused":false}')` after `cmd_resume`. The argument is a JSON
  text, as upstream sends it. The log gets `playback event: paused` / `running`.
- **Now playing:** with `--wallpaper-system-nowplaying` each `lsp_nowplaying` becomes one
  `livelyCurrentTrack(data)` call, and every load gets the last one again
  ([below](#now-playing)).
- **No page:** before the first load has finished, while a load runs, and while an error page is
  shown, calls are dropped (logged once per property as `page call dropped (no page): …`); the
  next load restores everything from the file and replays the last track.
- **Suspended:** a frozen page runs nothing, so calls are held: one per property and one for the
  track (the last value wins), at most 64 (the oldest goes first). After the resume they run in
  order, followed by the `IsPaused:false` event. A new load discards them.
- **Audio data:** with `--wallpaper-audio` the page gets `livelyAudioListener(array)` many times a
  second ([below](#audio-data)). These calls are never held.

### Audio data

With `--wallpaper-audio` (the wallpaper's `Arguments` pass `--audio`, or its type is `webaudio`)
`lively-player-web` hands the page what the default output plays, as upstream does with a WASAPI
loopback capture. The capture includes the wallpaper's own sound.

- **When:** right after every successful load, and again 2 s later for a page that defines the
  function from a deferred script, the player asks the page's main world whether
  `typeof livelyAudioListener === 'function'`. When neither answer finds it, the capture is never
  started and the log gets `audio: no livelyAudioListener, capture off`. The capture runs only
  while a page is loaded (not loading, not an error page), not suspended, and defines the
  listener; otherwise the stream is corked, so PipeWire does no work for it (`audio: corked` /
  `audio: uncorked` in the log; `pw-top` shows the node idle while the wallpaper is paused). A new
  load probes again and may retry a capture that failed.
- **Capture:** a PipeWire capture stream through libpipewire, on a thread of its own:

  | Property | Value |
  | --- | --- |
  | `node.name` | `lively-player-web-capture` |
  | `application.name` | `lively-player-web` |
  | `stream.capture.sink` | `true`: the monitor of the default output, following a change of the default output |
  | `media.role` | `Music` |
  | `node.latency` | `1024/48000` |
  | `node.passive` | `true`: the node does not keep the sink awake |

  The stream asks for 32-bit float, 48 kHz, stereo; PipeWire converts what the sink runs at, and
  the format it grants is logged as `audio: capture started (<rate> Hz, <channels> ch)`. Because
  the node is passive, the stream gets no data while nothing plays, and the format (and so that
  line) comes only once something plays.
- **Frames:** each frame is one call `livelyAudioListener(array)` with 128 non-negative numbers,
  rounded to 4 decimals, about 20 per second (one per 50 ms of audio, as upstream's loopback
  buffers; with the 1024-frame latency they come 43 or 64 ms apart). Frames that arrive while the
  stream is corked or a load runs are dropped. After 250 ms without a frame (the sink went idle)
  the page gets one all-zero frame, so bars settle.
- **Analysis:** this mirrors upstream's `NAudioVisualizerService`, so visualizers tuned on Windows
  get the same numbers and react the same way. Upstream transforms the first 4800 floats of each
  ~50 ms WASAPI buffer, interleaved stereo taken as one series, without a window. Here the newest
  2048 frames are interleaved the same way (L0 R0 L1 R1 …; a mono capture repeats each sample, and
  of more channels the first two count) and transformed unwindowed (4096-point FFT, the power of
  two nearest 4800). A bin's magnitude is |X| · √4800 / 4096: upstream's 1/√N scaling, matched to
  its 4800-point buffer so a tone gives the same number. Each magnitude is the mean of the last two
  frames' (one after a pause), and value i is (m[i−1] + m[i]) / 4 (value 0 is m[0] / 4), upstream's
  neighbour smoothing. Index 0 is the DC bin; as the interleaved series runs at twice the frame
  rate, a bin is 23.4 Hz wide at 48 kHz (upstream's 20 Hz), so the array reaches about 3 kHz. The
  values are not capped or normalised: a full-scale sine reaches about √4800 / 8 ≈ 8.7 at its
  index and the next, and a wallpaper scales them itself as it does on Windows.
- **Errors:** without a PipeWire server the page still loads, without audio data, and the player
  reports `audio: cannot start capture: <reason>` (`msg_console` category 1). A stream that fails
  later is reported as `audio: <reason>` and stays off until the next load. A player built without
  PipeWire reports `audio requested but the player was built without PipeWire` once.
- **Packages:** libpipewire-0.3 at build time (Fedora `pipewire-devel`, Ubuntu
  `libpipewire-0.3-dev`; optional, see [lively-player-web](#lively-player-web)) and at run time
  (Fedora `pipewire-libs`, present on every PipeWire desktop).

### Now playing

With `--wallpaper-system-nowplaying` (the wallpaper's `Arguments` pass `--system-nowplaying`) the
page learns which track the desktop plays. Upstream's Windows player read the media session
itself; here the daemon reads the session's MPRIS players (bus names `org.mpris.MediaPlayer2.*`)
and sends `lsp_nowplaying` to the player, which calls the page.

- **The call:** `livelyCurrentTrack(data)` with one string argument: the compact JSON text of the
  message's `Info`, or the text `null` when nothing plays. The page parses it, as with upstream:

  ```
  < {"Type":11,"Info":{"AlbumArtist":"Various","AlbumTitle":"Best Of","AlbumTrackCount":0,"Artist":"Band","Genres":["Rock","Pop"],"PlaybackType":"Music","Subtitle":"","Thumbnail":"iVBORw0KGgo=","Title":"Song","TrackNumber":3}}
    page: livelyCurrentTrack('{"AlbumArtist":"Various","AlbumTitle":"Best Of",…,"TrackNumber":3}')
  < {"Type":11,"Info":null}
    page: livelyCurrentTrack('null')
  ```

  The player writes the text again from the parsed object, with the keys in alphabetical order.
- **Fields:**

  | Field | From the MPRIS `Metadata` |
  | --- | --- |
  | `Title` | `xesam:title` |
  | `Artist` | `xesam:artist`, the names joined with `, ` |
  | `AlbumTitle` | `xesam:album` |
  | `AlbumArtist` | `xesam:albumArtist`, the names joined with `, ` |
  | `TrackNumber` | `xesam:trackNumber`; 0 when missing |
  | `Genres` | `xesam:genre`, an array; empty when missing |
  | `Thumbnail` | the cover at `mpris:artUrl` as base64 (below), or `null` |
  | `AlbumTrackCount` | always 0: MPRIS has no track count |
  | `Subtitle` | always `""` |
  | `PlaybackType` | always `"Music"` |

  A missing string is `""`, never `null`, because upstream wallpapers concatenate the fields without
  checking. A value of an unexpected type counts as missing; a single string is accepted where an
  array is expected, as some players send one.
- **Which player:** the one that most recently started playing (`PlaybackStatus` `Playing`); with
  none playing, `null`. A paused or stopped player counts as none, as does a player whose
  properties cannot be read, so pausing the last playing player gives `livelyCurrentTrack('null')`.
- **Cover art:** `Thumbnail` is the image's bytes as base64, without a `data:` prefix; its type is
  not sent. A `file://` URL is read every time (players reuse one path for changing covers). An
  `http://` or `https://` URL is fetched with a 5 s timeout, accepted only with an `image/*` or no
  `Content-Type`, and cached by URL (the last 16), failures included. Covers over 512 KiB, other
  schemes (a bare path too) and failures give `null`. The cap keeps the message well below the
  player's line limit: `lively-player-web` drops a stdin line over 1 MiB.
- **When:** the daemon sends a message when the result changes (the same text is not sent twice),
  and the current one to a wallpaper that starts on a display. The player keeps the last one. It
  calls the page for each message, again after every successful load (after the properties
  restore), and while suspended holds the call (the last one wins) until the resume, like the other
  page calls. A message that arrives while no page is loaded is replayed by the next load.
- **The daemon side:** the daemon watches the bus only while a running wallpaper has
  `--system-nowplaying`. Then it has two match rules: `NameOwnerChanged` with
  `arg0namespace='org.mpris.MediaPlayer2'`, and `PropertiesChanged` on `/org/mpris/MediaPlayer2`
  with `arg0='org.mpris.MediaPlayer2.Player'`. At the start it lists the bus names (`ListNames`)
  and reads each player's properties with `GetAll`; after that, a `PropertiesChanged` signal
  leads to a `GetAll` of its player 100 ms later, which covers the signals in between. Bus calls
  give up after 5 s. When the last such wallpaper closes, the rules are removed and the players
  forgotten, so `busctl --user monitor` shows no MPRIS traffic from the daemon. The daemon looks
  for the option only, not its value: with `--system-nowplaying false` it still sends, and the
  player ignores the messages.
- **Logs:** `daemon.log` gets `Now playing: <artist> - <title> (<bus name>)` or
  `Now playing: nothing` for each change. The player's log gets
  `nowplaying: ignored, started without --wallpaper-system-nowplaying` (once),
  `nowplaying: replayed after load` and `page call held: nowplaying`.
- **A page:**

  ```html
  <p id="track"></p>
  <img id="cover" hidden>
  <script>
    function livelyCurrentTrack(data) {
      const t = JSON.parse(data);  // null when nothing plays
      document.getElementById('track').textContent = t ? `${t.Artist} – ${t.Title}` : '';
      const cover = document.getElementById('cover');
      cover.hidden = !t?.Thumbnail;
      if (t?.Thumbnail) cover.src = 'data:image/jpeg;base64,' + t.Thumbnail;
    }
  </script>
  ```

  As the type is not sent, the page names one; Chromium sniffs the image, so
  `data:image/jpeg;base64,` also shows a PNG cover.

`playerctl metadata` (package `playerctl`) shows what the players publish.

### The flow over D-Bus

```
UI or busctl ── SetWallpaperProperty(display, name, value) ──► core: check the value,
                                                                write the display's copy (not for buttons)
                                                                ├─► lp_* to that display's player ──► livelyPropertyListener(name, value)
                                                                └─► signal WallpaperPropertiesChanged(display)
```

`ResetWallpaperProperties` copies the wallpaper's file over the copy, sends `lp_button`
`lively_default_settings_reload` with `IsDefault:true` (the player restores every value) and sends
the signal. The properties calls are serialized by a lock of their own, and every successful
`SetWallpaperProperty` and `ResetWallpaperProperties` sends the signal. Every call needs a
wallpaper running on the display (`NoProperties` otherwise).

The UI's Library page opens a **Customise** pane beside the library: **Customise Wallpaper** in the
context menu of a tile that runs on the selected display (the primary one when none is selected),
or **Customise…** in the top bar for the wallpaper running there. It shows one control per entry
of the file. Sliders, text boxes and colors are written 300 ms after the last change, the other
controls at once; **Restore default** calls `ResetWallpaperProperties`. The pane reloads its
values on `WallpaperPropertiesChanged` for its display, and closes when that display's wallpaper
is closed or replaced.

### Wallpaper options

The `Arguments` of `LivelyInfo.json` reach the player as described under [Launch](#launch):

| `Arguments` | The player gets | Effect |
| --- | --- | --- |
| `--pause-event true` | `--wallpaper-pause-event true` | `livelyWallpaperPlaybackChanged` (above). |
| `--audio` | `--wallpaper-audio` | `livelyAudioListener` ([Audio data](#audio-data)). A `webaudio` wallpaper gets `--wallpaper-audio true` without it. |
| `--system-nowplaying` | `--wallpaper-system-nowplaying` | `livelyCurrentTrack` ([Now playing](#now-playing)). |

`livelySystemInformation` (`lsp_perfcntr`) is not planned.

### By hand

With a wallpaper that has a `LivelyProperties.json` running on `DP-1`:

```bash
D="io.github.lively_linux.Daemon /io/github/lively_linux/Core io.github.lively_linux.Core1"
busctl --user call $D GetWallpaperProperties s DP-1               # the copy as one JSON string
busctl --user call $D SetWallpaperProperty sss DP-1 speed 75
busctl --user call $D SetWallpaperProperty sss DP-1 tint '"#FF8800"'     # strings are JSON, so quoted
busctl --user call $D SetWallpaperProperty sss DP-1 image '"stars.jpg"'  # folderDropdown: the file name
busctl --user call $D SetWallpaperProperty sss DP-1 shuffle null         # press a button
busctl --user call $D ResetWallpaperProperties s DP-1
busctl --user monitor io.github.lively_linux.Daemon                      # shows WallpaperPropertiesChanged
cat ~/.local/share/lively-wallpaper/library/saveData/wpdata/<wallpaper folder>/DP-1/LivelyProperties.json
grep -E 'properties:|page call|playback event|audio:|nowplaying:' ~/.local/state/lively-wallpaper/logs/player-web-DP-1.log
```

A page with `function livelyPropertyListener(name, value) { console.log(name, value); }` shows
each call as a `console info: …` line in the same log.

## lively-player-mpv

A .NET program that calls the native libraries through P/Invoke; no C code and no mpv binary.

**Libraries**, loaded before anything touches the compositor, so a missing one is reported without a
surface appearing:

| Library | Package (Fedora / Debian, Ubuntu) |
| --- | --- |
| `libmpv.so.2` | `mpv-libs` / `libmpv2` |
| `libwayland-client.so.0` | `libwayland-client` / `libwayland-client0` |
| `libwayland-egl.so.1` | `libwayland-egl` / `libwayland-egl1` |
| `libEGL.so.1` | `libglvnd-egl`, `mesa-libEGL` / `libegl1` |

OpenGL ES functions come from `eglGetProcAddress`, else `libGLESv2.so.2`.

**Wayland objects:** `wl_compositor` (up to v4), `zwlr_layer_shell_v1` (up to v4; KWin advertises
v5) and every `wl_output` (up to v4, for the name and scale). The output is the one named by
`--wallpaper-output` (default: `--wallpaper-display`).

**Surface:** one `wl_surface` with a `zwlr_layer_surface_v1` on that output, layer `background`,
namespace `lively-wallpaper`, size 0×0 and anchored to all four edges (the compositor picks the
output size), exclusive zone -1 (does not move for panels), no keyboard. It is committed without a
buffer and maps with the first video frame. A configure size of 0 falls back to
`--wallpaper-geometry`.

**Scale:** the integer `wl_output.scale` of the output, read once at start. The buffer is the
logical size times the scale, with `wl_surface.set_buffer_scale`. There is no
`wp_fractional_scale_v1`: at a fractional scale (125 %, 150 %) the compositor resamples the
integer-scaled buffer.

**Rendering:** EGL on the Wayland display (OpenGL ES 3, else ES 2, else desktop OpenGL), swap
interval 0, and the mpv render API (`vo=libmpv`) drawing into the window's framebuffer. mpv
options: `hwdec=auto-safe`, `loop-file=inf`, `keep-open=no`, `input-default-bindings=no`, `osc=no`,
`terminal=no`, `msg-level=all=warn`, `audio-client-name=lively-wallpaper`, `volume=<v>`,
`mute=<v == 0>`.

**Event loop:** Wayland, EGL and mpv all run on the main thread, which sleeps in `poll()` on the
Wayland socket and an eventfd. A stdin reader thread, the `SIGTERM`/`SIGINT` handlers and mpv's
wakeup and render-update callbacks only queue work and signal the eventfd.

**Frames** are paced by `wl_surface.frame` callbacks. KWin sends none while the screen is locked or
the surface is not painted; a frame that waits longer than 1000 ms is drawn anyway (about one frame
per second) and this is logged once. While paused nothing is drawn, except the first frame and
frames that answer a configure.

**Loaded:** `msg_wploaded {"Success":true}` is sent after mpv reported the file loaded and its
first frame was swapped, also when `cmd_suspend` arrived earlier.

**Commands:** `cmd_close` exits; `cmd_suspend`/`cmd_resume` set mpv's `pause`; `cmd_volume` sets
`volume`, and 0 sets `mute=yes`; `cmd_reload` loads the file again.

**Exit codes:**

| Code | When |
| --- | --- |
| 0 | `cmd_close`, stdin EOF, `SIGTERM`, `SIGINT`, or the compositor closed the layer surface (`closed`). |
| 1 | Invalid arguments, a missing library, no `zwlr_layer_shell_v1`, unknown output, lost Wayland connection, EGL or mpv failure, a file mpv cannot play (or that ends before its first frame), or mpv shut down. The player first sends `msg_console` (category 1) with the reason and, if not sent yet, `msg_wploaded {"Success":false}`, and writes `lively-player-mpv: <reason>` to stderr. |

**Log** (`--mpv-log`, appended, timestamped): the arguments, the bound Wayland versions and outputs,
the chosen output and scale, configure events, the EGL version, vendor and context, the libmpv
client API version, mpv warnings and errors, file loaded and end-of-file events, the loaded line
with `hwdec-current` (`no` means software decoding), received commands, the frame-callback timeout,
and the exit reason and code.

**Limitations:**

- On KDE Plasma the layer-shell background surface shares its stacking layer with plasmashell's
  desktop, so **desktop icons and widgets are covered** while a wallpaper runs; they come back when
  it is closed. A Plasma wallpaper plugin would keep them and may be added later as a KDE backend.
- X11 is not supported: wallpapers run in `lively-player-dummy`.
- GNOME has no `wlr-layer-shell` (Phase 7: a GNOME Shell extension).
- Integer scale only (see above).
- Other `wlr-layer-shell` compositors (Sway, Hyprland, …) should work but are untested.

**By hand** (from `src/lively`, after `dotnet build`):

```bash
ffmpeg -y -f lavfi -i testsrc=duration=5:size=640x360:rate=30 -pix_fmt yuv420p /tmp/t.mp4
wayland-info | grep -E "zwlr_layer_shell_v1|kde_output_order_v1"
P="dotnet lively/bin/Debug/net10.0/lively-player-mpv.dll"
$P --wallpaper-url /tmp/t.mp4 --wallpaper-type video --wallpaper-display DP-1 --wallpaper-geometry 2560x1440 \
   --wallpaper-volume 0 --wallpaper-backend wayland --wallpaper-output DP-1 --wallpaper-desktop kde --mpv-log /tmp/mpv.log
# prints {"Type":2,"Success":true} and the video plays behind the windows on DP-1; then type:
{"Type":7}              # pause
{"Type":8}              # resume
{"Type":9,"Volume":50}
{"Type":5}              # exit 0; Ctrl+D and kill -TERM also exit 0
```

If the surface never appears: `WAYLAND_DEBUG=1 $P ... 2>&1 | grep -E "zwlr_layer|configure|commit"`,
or KWin's debug console (`busctl --user call org.kde.KWin /KWin org.kde.KWin showDebugConsole`,
Surfaces tab, namespace `lively-wallpaper`).

## lively-player-web

A C++/Qt 6 program (`src/lively/lively.Player.Web`, CMake) that shows a web page with QtWebEngine
(Chromium) on a LayerShellQt surface. `dotnet build` builds it through `lively.Player.Web.proj`
when the development packages are installed (see the [README](../README.md#building)) and copies
it next to the daemon, the UI and the tests.

**Packages:**

| Needed for | Fedora |
| --- | --- |
| Building | `gcc-c++ cmake qt6-qtbase-devel qt6-qtdeclarative-devel qt6-qtwebengine-devel layer-shell-qt-devel` |
| Building, optional: audio data for visualizers | `pipewire-devel` |
| Running | `qt6-qtwebengine layer-shell-qt`, and `pipewire-libs` for audio data |

Ubuntu 24.04 ships LayerShellQt for Qt 5 only, so the player cannot be built there (its PipeWire
package would be `libpipewire-0.3-dev`).

**Audio data** is the CMake option `LIVELY_WEB_AUDIO` (on by default), which looks for
`libpipewire-0.3` with pkg-config. When it is not found the player is built with a stub capture
(every `--wallpaper-audio` wallpaper then logs
`audio requested but the player was built without PipeWire`) and `lively.Player.Web.proj` warns
with `LIVELYWEB02`. CMake caches the probe, so run `dotnet clean` after installing
`pipewire-devel`; `-DLIVELY_WEB_AUDIO=OFF` in `WebPlayerCMakeArgs` turns it off without a warning.

**Arguments:** the `--wallpaper-*` set above (`--wallpaper-output`, else `--wallpaper-display`, is
required, unless `--wallpaper-span` names the outputs: [Span mode](#span-mode)),
`--web-log <path>`, `--web-profile <dir>`, `--wallpaper-property <path>`,
`--wallpaper-pause-event [true|false]`, `--wallpaper-audio [true|false]`
([Audio data](#audio-data)) and `--wallpaper-system-nowplaying [true|false]`
([Now playing](#now-playing)). `--wallpaper-url` is an absolute path, a
`file:` URL or an `http(s)` URL; `--wallpaper-type url` also marks the page as remote. Unknown
`--wallpaper-*` arguments are ignored, other unknown options are logged.

**Before Qt starts** the player checks the arguments and the page file, connects to
`WAYLAND_DISPLAY` and looks for `zwlr_layer_shell_v1`, so these failures are reported without a
surface appearing. It then forces the Wayland platform plugin.

**Surface:** a frameless Qt Quick window on the `QScreen` named by `--wallpaper-output`, made a
LayerShellQt layer surface: layer `background`, namespace `lively-wallpaper`, anchored to all four
edges, exclusive zone -1, keyboard interactivity none, not activated on show. The window is the
output size (`--wallpaper-geometry` when given). Pointer input reaches the page through the default
input region; keyboard input never does.

**Page:** a full-window `WebEngineView`. WebGL and accelerated 2D canvas are on, media plays without
a user gesture, local pages may load remote and `file:` URLs, the background is black. Refused, and
logged as `refused …`: new windows, downloads, file, color and authentication dialogs, full screen,
every permission request (camera, microphone, location, notifications, …), protocol handlers, file
system access, screen sharing, web authentication, client certificates and invalid server
certificates. The context menu and tooltips are not shown. `alert`, `confirm` and `prompt` are dismissed
(a "leave page?" dialog is accepted, so a reload is never blocked).

**Profile:** with `--web-profile <dir>` the QtWebEngine profile (cache, cookies, local storage) is
kept in that directory, which is created when missing; the core passes one directory per display,
`~/.cache/lively-wallpaper/WebEngine/<display>`, because two Chromium instances must not share one.
Without it the profile is off the record. Permission decisions are never stored. Qt Quick writes its
shader pipeline cache to `~/.cache/lively-wallpaper/lively-player-web`
(`QSG_RHI_DISABLE_DISK_CACHE=1` turns it off).

**Loaded:**

- A local page: `msg_wploaded {"Success":true}` once the page has loaded and the first frame was
  drawn. A failed load (for example a missing file) is an error: the player exits 1.
- A `url` wallpaper: `msg_wploaded {"Success":true}` as soon as the surface shows its first frame,
  whether or not the site has loaded. A failed load is reported on `msg_console` (category 1) and
  retried every 15 s, so a wallpaper restored at login before the network is up recovers.
- After every successful load the player probes WebGL in an isolated script world and reports
  `WebGL: <context>, <version>, renderer <renderer>` on `msg_console`, or `WebGL: no context`.

**Commands:**

- `cmd_close` exits 0; `cmd_reload` reloads the page.
- `cmd_suspend` grabs the current frame into a still image that covers the window, hides the view,
  sets its lifecycle state to `Frozen` (Chromium stops the page's scripts and rendering) and mutes
  it. `cmd_resume` makes the page active again and drops the still 250 ms later. A suspend that
  arrives before the load takes effect once loaded; a reload or retry during a suspend waits for
  the resume. Chromium pauses the `<video>` and `<audio>` elements of a frozen page and does not
  play them again, so a script that the player adds to every frame (also cross-origin iframes, in
  an isolated world the page cannot see) remembers on the page's `freeze` event which of its
  document's media elements were playing and plays them again on `resume`. Web Audio
  (`AudioContext`) runs again by itself.
- `cmd_volume` 0 mutes, any other value unmutes: QtWebEngine has no per-page volume level. The
  value from `--wallpaper-volume` applies from the start. Sound goes to the default output as a
  PulseAudio/PipeWire stream with `application.name` and node name `lively-player-web`, created
  by Chromium's audio process (`QtWebEngineProcess`) once the page plays sound while unmuted; a
  player muted from the start has no stream. Muting and `cmd_suspend` cork the stream.
- `cmd_screenshot` ([Screenshots](#screenshots)): `Delay` starts at the request when the page has
  loaded, else when it has; the capture is at least 250 ms after the load. While a page's load
  keeps failing (a `url` wallpaper retrying) the request waits, so an error or blank page is never
  captured. The picture is what the window shows (the
  still frame while suspended), written to a temporary file and renamed. One request is pending at
  a time: a newer one replaces it, and the replaced one is answered with `Success:false`.
- The `lp_*` commands become `livelyPropertyListener` calls in the page, and with
  `--wallpaper-pause-event` a suspend and resume call `livelyWallpaperPlaybackChanged`
  ([LivelyProperties and the JavaScript API](#livelyproperties-and-the-javascript-api)).
  With `--wallpaper-audio`, `cmd_suspend` corks the audio capture and `cmd_resume` uncorks it
  ([Audio data](#audio-data)).
- With `--wallpaper-system-nowplaying`, `lsp_nowplaying` becomes a `livelyCurrentTrack` call
  ([Now playing](#now-playing)); without it the message is logged once and ignored.
- Every command is echoed as `msg_console` `received <name>`; a malformed line is answered with
  `invalid message: …` (category 1).

**Console:** messages of the page go to `msg_console` (category 2) as
`console <level>: <message> (<source>:<line>)` and to the log. They are limited to a burst of 20,
then 5 per second; the number dropped is reported once a second. Each is cut at 4096 characters.

**stdout** carries only protocol lines. At start the player moves its protocol output to a private
descriptor and points fd 1 at stderr, so whatever Qt, Chromium, its helper processes or the GL
drivers print cannot corrupt the protocol.

**Exit codes:**

| Code | When |
| --- | --- |
| 0 | `cmd_close`, stdin EOF, `SIGTERM`, `SIGINT`, or the compositor closed the layer surface. |
| 1 | Invalid arguments, a missing page file, no Wayland session, no `zwlr_layer_shell_v1`, unknown output (`unknown output X (outputs: DP-1, DP-2, DP-3)`), the profile directory cannot be created, a local page fails to load before it was shown, the output was removed (span mode: `outputs changed`), a span mode failure ([below](#span-mode)), the web render process ended, or a fatal Qt error. The player first sends `msg_console` (category 1) with the reason and, if not sent yet, `msg_wploaded {"Success":false}`, and writes `lively-player-web: <reason>` to stderr. |

**Log** (`--web-log`, appended, timestamped): the arguments, the chosen output with size, position
and device pixel ratio, the profile, load events, the WebGL line, received commands, suspend and
resume, the `properties:` lines (`properties: restored N from <path>` or the reason a file could
not be used), held and dropped page calls, playback events, the `audio:` lines (`capture connecting`,
`capture started (<rate> Hz, <channels> ch)`, `corked`, `uncorked`,
`no livelyAudioListener, capture off`, `cannot start capture: <reason>`), the `nowplaying:` lines,
screenshots, refusals, page console messages, Qt warnings (`qt: …`) and the exit reason and code.

**Tests:** the parts that need only Qt Core (properties, page calls, options including
`--wallpaper-span`, protocol, the audio spectrum, the span layout `SpanLayout`) are the
static library `lively-player-web-core`, tested by `lively-player-web-tests` (Qt Test, registered
with CTest; the CMake option `LIVELY_WEB_TESTS`, on by default, builds it). After `dotnet build`
run `ctest --test-dir lively.Player.Web/obj/Debug/cmake --output-on-failure` from `src/lively`
(`build` for the build alone, below); CI's Fedora job runs it too. `dotnet test` drives the real
player for loading, pause and resume, screenshots, exit codes, the properties restore, `lp_*`
calls, the pause event, held calls, `livelyAudioListener` frames, `livelyCurrentTrack` calls and
span mode (`WebPlayerProcessTests`; span mode in `SpansAllOutputs`). The unit tests need no
PipeWire server; the audio test passes without one, or without sound playing, and says so in its
output.

**Limitations:**

- One Chromium instance (with its helper processes) per display, a few hundred MB each; one for a
  span wallpaper.
- Mute and unmute only, no volume level.
- Media elements outside the document (`new Audio()` never attached) or in shadow trees stay
  paused after `cmd_suspend` and `cmd_resume`.
- Sites with a cookie consent dialog (YouTube in the EU) keep their video paused until the choice
  is clicked in the wallpaper (mouse input works); the profile keeps the choice.
- No keyboard input, so pages that need a login cannot be signed into.
- Desktop icons and widgets are covered on KDE, as with `lively-player-mpv`.
- `livelySystemInformation` is not planned.
- Audio data: the bins are 23.4 Hz wide rather than upstream's 20 Hz (a 4096-point transform
  instead of 4800), so a tone lands at an index about 15 % lower than on Windows. Plasma may show
  an audio-recording indicator while a visualizer plays; whether it does was not yet checked.
- `mediump` precision: on Mesa/AMD, QtWebEngine's ANGLE uses the OpenGL ES backend and the driver
  runs `mediump` at 16-bit precision (`getShaderPrecisionFormat` reports 10 bits). Pages that rely
  on desktop Chrome treating `mediump` as `highp` can render wrongly; `highp` in the page's shader
  fixes them.
- While the session is locked KWin sends no frame callbacks: pages do not animate, and a player
  started then may not draw its first frame (and so not report loaded) until the session is
  unlocked.
- Span mode: web wallpapers only; every named output must be present at start; one Chromium page
  of the bounding box's size, so the cost of WebGL grows with it; OpenGL and the basic render loop
  are forced; touch is not forwarded. Mixed device pixel ratios (rendered at the largest, the
  other slices downscaled), fractional scales and device pixel ratios other than 1 are untested.

**By hand** (from `src/lively`, after `dotnet build`):

```bash
P=lively/bin/Debug/net10.0/lively-player-web
$P --wallpaper-url ~/pages/aurora.html --wallpaper-type web --wallpaper-output DP-1 --web-log /tmp/web.log
# prints started …, {"Type":2,"Success":true} and WebGL: …; the page shows behind the windows on DP-1
{"Type":7}                                                          # suspend
{"Type":8}                                                          # resume
{"Type":9,"Volume":50}                                              # unmute (0 mutes)
{"Type":6,"Format":0,"FilePath":"/tmp/shot.jpg","Delay":500,"Width":480}
{"Type":12,"Name":"speed","Value":75,"Step":1}                      # livelyPropertyListener("speed", 75)
{"Type":11,"Info":{"Title":"Song","Artist":"Band"}}                 # with --wallpaper-system-nowplaying: livelyCurrentTrack('{"Artist":"Band","Title":"Song"}')
{"Type":5}                                                          # exit 0; Ctrl+D and kill -TERM also exit 0
$P --wallpaper-url ~/pages/aurora.html --wallpaper-type web --wallpaper-display span --wallpaper-span DP-1,DP-3,DP-2 \
   --web-log /tmp/span.log
# span mode: one page across DP-1, DP-3 and DP-2; the same commands work, the screenshot is the whole page
```

The sound stream: `pactl list sink-inputs | grep -B20 'application.name = "lively-player-web"'`
shows its state (`Corked`, `Mute`); `pactl list sink-inputs short` does not name the application.
The audio capture of a `--wallpaper-audio` wallpaper is the node `lively-player-web-capture` in
`pw-top` (idle while corked or while nothing plays).

Built alone: `cmake -S lively.Player.Web -B lively.Player.Web/build -DCMAKE_BUILD_TYPE=Release &&
cmake --build lively.Player.Web/build -j` (the `build/` folder is ignored by git).

### Span mode

With `--wallpaper-span` the player shows one page across several outputs. The core starts it this
way for a wallpaper on the pseudo display `span`
([Core1 methods and signals](#core1-methods-and-signals)).

- **Arguments:** `--wallpaper-span <name>[,<name>…]` names the outputs; the names are trimmed, and
  an empty or repeated one is an error (`invalid --wallpaper-span "…", …`). A name no output has
  fails as with one output (`unknown output X (outputs: …)`). `--wallpaper-output` and
  `--wallpaper-display` are not needed and name no output. `--wallpaper-geometry` is accepted but
  not used: the page size is the bounding box of the outputs' `QScreen::geometry()` (logical
  pixels in the compositor's global space). The other options work as with one output.
- **Surfaces:** the page (`WallpaperView.qml`, the same `WebEngineView` as with one output) lives
  in an offscreen `QQuickWindow` driven by a `QQuickRenderControl`. It is laid out at the bounding
  box's size and rendered at the largest device pixel ratio of the outputs into one OpenGL texture,
  mirrored so that the page's top row is the texture's first row. Every output gets a layer-shell
  window with the settings of **Surface** above, whose `SliceItem` draws that output's part of the
  texture (a `QSGImageNode` with a source rect, linear filtering). Parts of the bounding box that no
  output covers are laid out but not shown.
- **Graphics:** everything shares one QRhi and one OpenGL context on the GUI thread. The player sets
  `QSG_RENDER_LOOP=basic` unless the variable is set (a value set by the user is kept) and selects
  the OpenGL scene graph API. A `QSG_RHI_BACKEND` other than OpenGL fails with
  `span mode needs the OpenGL scene graph backend, not <API>`. The texture is a native GL texture,
  not a `QRhiTexture`, because the QRhi headers are only in Fedora's `qt6-qtbase-private-devel`. A
  page larger than `GL_MAX_TEXTURE_SIZE` fails with
  `span mode: the page needs a <W>x<H> texture, the GPU allows at most <N>x<N>`.
- **Frames:** the render control's `sceneChanged` and `renderRequested` schedule one offscreen
  frame, coalesced, at most one per 1000 / (highest refresh rate of the outputs) ms (60 Hz when
  none is reported). Each slice window then updates, paced by its output's frame callbacks.
- **Loaded:** as with one output (a local page after its load, a `url` wallpaper as soon as it is
  shown); shown means that every slice window has swapped its first frame.
- **Suspend:** there is no still frame. Rendering into the texture stops before the view is frozen,
  so the slices keep the last frame; `cmd_resume` renders a frame at once.
- **Screenshots:** `cmd_screenshot` reads the texture back (`glReadPixels`): the whole bounding box
  at the render scale, also while suspended.
- **Input:** pointer events of each slice window (press, release, double click, move, hover, enter
  and leave, wheel) go to the page window with the position moved by the output's place in the
  bounding box (`SpanLayout::toPage`). The keyboard never reaches the page; touch is not forwarded.
  For the tests, with the environment variable `LIVELY_WEB_INPUT_TEST` set, the player sends the
  last output's slice window, 3 s after the surface was shown, a synthetic Enter at (0, 20) and a
  mouse move to (10, 20), and one second later a left press and release there and a Leave, as if
  they came from the compositor.
- **Outputs:** a spanned output removed, its geometry changed, or any output added ends the player
  with `outputs changed` (exit 1); the daemon starts it again on the new bounding box. A slice
  window closed by the compositor ends it with exit code 0, as with one output.
- **Log:** besides the lines of single-output mode:

  ```
  output DP-1: 2560x1440 at 0,0, device pixel ratio 1               (one per output)
  span: union 7040x1440 at 0,0, render scale 1, texture 7040x1440
  render loop basic, OpenGL
  slice DP-1: shares the page's QRhi                                 (one per output)
  slice DP-1 shown, 2560x1440                                        (one per output)
  surface shown, 7040x1440
  loaded file:///home/user/pages/aurora.html (web) on span DP-1,DP-3,DP-2
  rendering paused                                                   (cmd_suspend)
  suspended: page frozen, no still frame
  rendering resumed                                                  (cmd_resume)
  output DP-2 removed                                                (or added, or changed to …)
  ```

- **Exit codes:** as with one output. Span mode adds, with exit code 1: `outputs changed`, an
  invalid `--wallpaper-span`, the OpenGL and texture failures above, and the other failures to set
  up the page, the texture or a slice window (for example
  `cannot create the window for output <name>`).
