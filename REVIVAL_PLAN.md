# Lively Linux — revival assessment and action plan

Assessed 2026-11-16 on Fedora 44, KDE Plasma 6.8.2 (Wayland), .NET SDK 10.0.113.

## Verdict

Nothing blocks a revival. The catch is scope: this repository is a UI skeleton, not a
half-finished port. Reviving it means building the wallpaper engine, which was never started.

## What is in the repository

- 3 projects, about 1,600 lines of C#/XAML. Last code commit: December 2021.
- Works: an Avalonia window with a library grid that reads `LivelyInfo.json` folders, and an About page.
- Missing: wallpaper rendering, players, settings, IPC, multi-monitor handling, import/export
  wiring, tray, autostart, tests, CI, packaging. The context menu entries are placeholders.

## What was checked

| Check | Result |
| --- | --- |
| Build of the original code (`net5.0`, Avalonia 0.10.10) on SDK 10 | Built with 0 errors but could not run: .NET 5 runtime is end-of-life and not installed. |
| Upgrade to `net10.0` + Avalonia 12.1.6 | Applied in Phase 1. Builds with 0 errors and the window starts (through XWayland). |
| License | GPL-3.0 here and upstream. No obstacle; the project must stay GPL-3.0. |
| Upstream | Moved to `lively-community/lively`, active, Windows-only (WPF core + WinUI 3). "Linux port" issue #220 is still open. The original `rocksdanister/lively-linux` repository no longer exists. |
| Compositor on this machine | KWin advertises `zwlr_layer_shell_v1` v5, `org_kde_plasma_window_management`, `ext_idle_notifier_v1`. |
| Native libraries | QtWebEngine, LayerShellQt and libvlc are installed. mpv/libmpv, gtk4-layer-shell and WebKitGTK 6.0 are in the Fedora repositories. |

Not checked at the time: whether a layer-shell surface coexists with Plasma's own desktop (icons,
widgets). That was spike A below; Phase 3 answered it (the surface covers them).

## Constraints to design around

1. **The Windows engine cannot be ported.** It relies on Win32 window tricks, WPF, WebView2,
   CefSharp and Media Foundation. What carries over: the wallpaper formats (`LivelyInfo.json`,
   `LivelyProperties.json`, the JavaScript API) and possibly the upstream `netstandard2.0`
   libraries (`Lively.Common`, `Lively.Models`, `Lively.Grpc.*`), after an audit for Win32 calls.
2. **Linux has no single wallpaper API.** `wlr-layer-shell` covers KDE, Hyprland, Sway, COSMIC
   and similar compositors. GNOME does not implement it and needs a Shell extension. X11 needs
   a desktop-type window. Each is a separate backend.
3. **On KDE, plasmashell owns the desktop surface.** A separate background surface is likely to
   either cover desktop icons or sit hidden behind Plasma's wallpaper. The native route is a
   Plasma wallpaper plugin (QML). Phase 3 confirmed the first: a `background` layer surface covers
   Plasma's desktop icons and widgets.
4. **Avalonia fits the manager UI, not the wallpaper surface.** Avalonia 12.1 has a Wayland
   backend, but no layer-shell support was found. Wallpapers should render in separate player
   processes, which is also how upstream is structured.
5. **Web wallpapers need an embedded browser.** Options: QtWebEngine (Chromium), WebKitGTK, or
   CEF. This is the largest compatibility risk, since many Lively wallpapers use WebGL and the
   audio API. Phase 4a chose QtWebEngine in a C++/Qt 6 player (see its notes).
6. **Wayland hides global state.** Pause rules (fullscreen, focused app) and audio capture need
   compositor-specific protocols, PipeWire, MPRIS and UPower rather than one API.
7. **Windows application wallpapers (`.exe`)** are out of scope.
8. **This checkout sits on an NTFS/exFAT (fuseblk) mount.** Every file shows mode `777` (owner
   root), so builds work and the apphosts (`lively`, `lively-daemon`, `lively-player-mpv`) run
   from the build folder. Permissions cannot be changed and symlinks do not work, so anything
   that depends on them (packaging) is safer on a Linux filesystem.

## Recommended direction

- Target KDE Plasma on Wayland first, then generic layer-shell compositors, then GNOME and X11.
- Keep C#/Avalonia for the manager app and a core service.
- One player program per kind of wallpaper, each on its own layer-shell surface: videos in a pure
  .NET player on libmpv (Phase 3), web pages in a C++/Qt 6 player on QtWebEngine and LayerShellQt
  (Phase 4a). This replaces the earlier idea of one Qt 6/QML player for both. A Plasma wallpaper
  plugin stays an option for keeping the desktop icons on KDE.
- Rejected for web wallpapers in Phase 4a: WebKitGTK driven from .NET (GTK 4, gtk4-layer-shell),
  CEF with offscreen rendering, and a PySide6 host. QtWebEngine was chosen for Chromium's
  compatibility with interactive websites and WebGL.

## Action plan

### Phase 0 — Spikes and decisions

- Spike A: QML + LayerShellQt window on the background layer playing a video. Record how it
  stacks against Plasma's desktop icons and widgets.
- Spike B: minimal Plasma wallpaper plugin showing a video and a `WebEngineView`.
- Decide: player technology, first desktop target, project name and relationship to upstream.

### Phase 1 — Modernize the foundation (done)

- Move to `net10.0` and Avalonia 12.1.x; update NLog, Octokit, SharpZipLib, Newtonsoft.Json.
- Remove the stale MyGet feed in `src/lively/lively/nuget.config`.
- Add `x:DataType` and compiled bindings; replace the hand-rolled `ObservableObject` with
  CommunityToolkit.Mvvm; add dependency injection (the existing TODO in `App.axaml.cs`).
- Fix the `SelectedItem` setter in `LibraryViewModel.cs`, which never stores its value.
- Move user data from `<app_folder>/userdata` to XDG directories.
- Add unit tests for models and zip helpers, a GitHub Actions build, and an accurate README.
- Found while testing and fixed: zip extraction accepted entries outside the destination
  folder, and zip creation dropped a character from entry names for folders ending in `/`.

### Phase 2 — Core architecture (done)

- Split into a core service (wallpaper state, monitor layout, settings) and the UI.
- IPC between UI, core and players: gRPC over a Unix socket (matches upstream) or D-Bus.
- Abstractions: `IWallpaperPlayer`, `IDesktopBackend`, `IDisplayManager`. Single-instance handling.

Notes on what was built (details in [docs/ipc.md](docs/ipc.md)):

- UI ↔ core uses the D-Bus session bus (`io.github.lively_linux.Core1`), with
  `Tmds.DBus.Protocol` and proxies/handlers generated by `Tmds.DBus.Generator` from the
  introspection XML. Single instance is bus-name ownership for both the daemon and the UI; a second
  UI activates the first through `org.freedesktop.Application`.
- `lively.Core` is hosted by `lively-daemon`; the Avalonia app is a pure client and starts the
  daemon when needed. Core ↔ player uses upstream's JSON-line messages on stdin/stdout. Only
  `lively-player-dummy` exists: it speaks the protocol and renders nothing.
- Displays come from Wayland `wl_output` (v4 names) through P/Invoke to libwayland-client, so any
  Wayland compositor works. Hot-plug is detected by polling every 5 s. Only the integer scale is
  known, and Wayland has no primary display: the output at (0, 0) is taken as primary, which may
  not match KDE's own primary.
- One wallpaper per display. The span arrangement came in Phase 4.5, for web wallpapers only;
  the duplicate arrangement is not implemented.
- Desktop backends detect the session (Wayland/X11, KDE/GNOME/wlroots-like) but do not place
  wallpapers yet.

### Phase 3 — MVP: video wallpapers on KDE Wayland (done)

- Player process with mpv; set and close a wallpaper from the library; one wallpaper per monitor.
- Replace the dummy player with the mpv player over the same protocol and launch arguments.
- Real placement in `IDesktopBackend` (layer-shell surface or Plasma wallpaper plugin).
- Start the daemon through a D-Bus activation file or a systemd user unit instead of from the UI.
- Import a video file (generate `LivelyInfo.json` and a thumbnail with ffmpeg).
- Restore wallpapers at login (XDG autostart); basic pause and resume.

Notes on what was built (details in [docs/ipc.md](docs/ipc.md)):

- Placement: `lively-player-mpv` shows the video on a `wlr-layer-shell` surface in the
  `background` layer, one per output (namespace `lively-wallpaper`, anchored to all edges,
  exclusive zone -1). On KDE this surface shares the stacking layer with plasmashell's desktop, so
  desktop icons and widgets are covered while a wallpaper runs. The user accepted this. A Plasma
  wallpaper plugin (QML) keeps the icons but ties playback to plasmashell and needs a separate
  QML player; it was rejected for now and stays an option for an icon-friendly KDE backend. Also
  rejected: a player written in C, and wrapping `mpvpaper`.
- The player is pure .NET: P/Invoke to libmpv (render API), libwayland-client, libwayland-egl and
  libEGL, with the `wl_interface` tables of the layer-shell protocol built by hand
  (`WaylandInterfaceTable.cs`, shared with `lively.Core`). Wayland, EGL and mpv run on one thread
  that sleeps in `poll()`; frames are paced by frame callbacks, with a 1 s timeout because KWin
  sends none while the screen is locked. It uses the Phase 2 protocol and launch arguments
  unchanged and exits 0 on close, stdin EOF, signals and `closed`, 1 on any failure (missing
  library included). No C toolchain is needed; libmpv (`mpv-libs`, Debian `libmpv2`) must be
  installed.
- Player choice is `IDesktopBackend.PlayerFor`: on Wayland, videos and GIFs go to
  `lively-player-mpv` (also when the compositor lacks layer-shell, so the player reports the
  reason); X11, unknown sessions and fake displays keep `lively-player-dummy`.
- Primary display: the enumerator binds `kde_output_order_v1` (first output = primary), else
  `kde_primary_output_v1`, else takes the output at (0, 0). KWin 6.8 advertises only the output
  order; the old (0, 0) rule picked the wrong output on the three-monitor test machine.
- Import: `ImportVideo` copies the file into `library/wallpapers/<slug>`, reads it with `ffprobe`,
  makes `thumbnail.jpg` with `ffmpeg` and writes `LivelyInfo.json` last; on failure the folder is
  removed. The UI has an **Import video…** button, imports its file arguments, and a second
  instance forwards them with `org.freedesktop.Application.Open`.
- Start-up: `lively-daemon --install-user` writes a D-Bus activation file and an application
  launcher that point at the build folder (re-run after building elsewhere); `--uninstall-user`
  removes them. The UI calls `StartServiceByName` and falls back to spawning the daemon from its
  own folder. The activated daemon runs as a transient systemd user unit (dbus-broker) with the
  user manager's environment and logs to the journal. The daemon keeps
  `~/.config/autostart/io.github.lively_linux.Daemon.desktop` in line with the `Startup`
  setting; no systemd unit of our own.
- Pause and volume: `SetPaused`/`GetPaused`/`PausedChanged` pause every wallpaper, not persisted.
  New setting `WallpaperVolume`, default 0 (muted), applied to running wallpapers when changed.
- Known limitations: desktop icons and widgets covered on KDE; only the integer `wl_output.scale`
  (no `wp_fractional_scale_v1`), read once when the player starts; no wallpaper on X11 (dummy
  player); GNOME has no layer-shell; other layer-shell compositors untested; no settings page yet
  (`Startup` is set over D-Bus; `WallpaperVolume` got a control on the Library page in Phase 4a);
  the core does not send `cmd_reload` or mute yet. Not checked: whether a plasmashell restart stacks its desktop above the wallpaper.

### Phase 4a — Web wallpapers: websites (done)

- Web player for local HTML wallpapers and websites, one per monitor, with WebGL, mouse input,
  pause and volume.
- Import an HTML file or a page folder; add a website address; thumbnails for web wallpapers.

Notes on what was built (details in [docs/ipc.md](docs/ipc.md)):

- Engine: QtWebEngine (Chromium) in `lively-player-web`, a small C++/Qt 6 program built with CMake
  (`src/lively/lively.Player.Web`), the first part of the project that is not .NET. It was chosen
  over WebKitGTK from .NET, CEF offscreen rendering and a PySide6 host, for Chromium's
  compatibility with interactive websites and WebGL. `web`, `webaudio` and `url` wallpapers go to
  it on Wayland; `videostream` and `picture` stay on the dummy player.
- Surface: a full-window `WebEngineView` (QML) on a LayerShellQt `background` layer surface of its
  output, namespace `lively-wallpaper`, anchored to all edges, exclusive zone -1, keyboard
  interactivity none. Pointer input reaches the page; the keyboard never does.
- Page: WebGL and accelerated 2D canvas on, media plays without a user gesture, local pages may
  load remote and `file:` URLs, black background. Refused and logged: new windows, downloads, file,
  color and authentication dialogs, the context menu, full screen, every permission request,
  protocol handlers, client certificates and invalid server certificates. JavaScript dialogs are
  dismissed.
- Loaded: a local page sends `msg_wploaded` after its load and the first frame; a failed load
  fails the player. A `url` wallpaper reports loaded as soon as its surface is shown and retries a
  failed load every 15 s, so a wallpaper restored at login before the network is up recovers.
- Pause: `cmd_suspend` grabs the current frame into a still image, hides the view, sets its
  lifecycle state to `Frozen` and mutes it; `cmd_resume` reverses this. Chromium pauses the
  `<video>`/`<audio>` elements of a frozen page and never plays them again, so a pause used to stop
  a page's video and sound for good; a script in every frame (application world) now plays the
  elements that were playing at the freeze again on resume. Volume: QtWebEngine has no per-page
  volume, so `cmd_volume` 0 mutes and any other value unmutes.
- Volume control: the Library page has a **Mute**/**Unmute** button and a 0-100 slider for
  `WallpaperVolume` (read at start; written 300 ms after the last slider change, at once for the
  button, through `GetSettings`/`SetSettings` so the other settings are kept). Unmute restores the
  last level above 0, else 50. The default stays 0, so every wallpaper starts muted until the user
  turns the volume up; this was the cause of "a YouTube wallpaper has no sound" on 2026-11-20.
- Profiles: one QtWebEngine profile per display in `~/.cache/lively-wallpaper/WebEngine/<display>`
  (`--web-profile`), so two players never share a storage path. Cookies and local storage persist
  there. Qt Quick keeps its shader pipeline cache in `~/.cache/lively-wallpaper/lively-player-web`.
- Console and log: the page's console goes to `msg_console` and the player log, limited to a burst
  of 20 messages, then 5 per second, each cut at 4096 characters. After a load the player reports
  the WebGL context and GL renderer, for example
  `WebGL: webgl2, WebGL 2.0 (OpenGL ES 3.0 Chromium), renderer ANGLE (AMD, …)`. stdout carries only
  protocol lines: the player keeps the original descriptor for them and points fd 1 at stderr, so
  output of Chromium and the GL drivers cannot corrupt the protocol.
- Import: `ImportWeb` copies an `.html`/`.htm` file alone, or a page folder with its subfolders
  (entry `index.html`, else `index.htm`, else the only HTML file); the title comes from `<title>`.
  A folder that already is a Lively web wallpaper keeps its `LivelyInfo.json`. Symbolic links are
  not followed out of the folder. `AddUrl` adds an http(s) address as a `url` wallpaper; addresses
  with a user name or password are refused. The UI has **Import…** (videos and HTML files),
  **Import folder…** and **Add URL…**; file arguments and `Open` also take page files, folders and
  http(s) addresses.
- Thumbnails: when a web wallpaper from the library loads without a thumbnail (and the wallpapers
  are not paused), the core sends `cmd_screenshot` (JPEG, 480 pixels wide, 3 s after the load).
  On success it sets `Thumbnail` in `LivelyInfo.json` and sends the new `WallpaperUpdated` signal;
  the UI reloads that tile. One request per folder at a time; a failed one is tried again the next
  time the wallpaper starts.
- Build: `lively.Player.Web.proj` (Microsoft.Build.NoTargets) runs CMake during `dotnet build`, and
  the daemon, UI and tests copy the binary next to them. Without cmake, a C++ compiler or the Qt 6
  WebEngine and LayerShellQt development packages, the build warns (`LIVELYWEB01`) and continues;
  web wallpapers then fail with a message naming the packages. `-p:BuildWebPlayer=false` skips the
  step. CI compiles the player in a Fedora container; the Ubuntu job takes the warning path
  (Ubuntu 24.04 ships LayerShellQt for Qt 5 only).
- Known limitations:
  - One Chromium instance per monitor, a few hundred MB each.
  - Mute and unmute only, no volume level.
  - Media elements that are not in the document (`new Audio()` never attached) or sit in shadow
    trees stay paused after a pause and resume; Web Audio resumes by itself.
  - Sites with a cookie consent dialog (YouTube in the EU) keep their video paused until the choice
    is clicked in the wallpaper; the choice is kept in the display's profile.
  - Mouse only; the wallpaper never takes keyboard focus, so pages that need a login cannot be
    signed into.
  - Desktop icons and widgets are still covered on KDE, as in Phase 3, and a web wallpaper also
    takes the mouse clicks meant for them. Plasma's desktop and the wallpaper are both
    background-layer surfaces; KWin draws the one mapped last on top and a client cannot lower
    itself. Accepted by the user for Phase 4a on 2026-11-20; see the option under Phase 7.
  - Audio visualizers got no audio data in Phase 4a; 4b.2 (done) added it.
  - `mediump` precision: on Mesa/AMD, QtWebEngine's ANGLE uses the OpenGL ES backend and the
    driver really runs `mediump` at reduced (16-bit) precision (`getShaderPrecisionFormat` reports
    10 bits). Pages that rely on desktop Chrome treating `mediump` as `highp` can render wrongly;
    changing the page's shader to `highp` fixes such a page. Tried without success: `QT_OPENGL=desktop`,
    `QSG_RHI_BACKEND=vulkan`, `AMD_DEBUG=nofp16`, driconf `radeonsi_mediump=false`,
    `--use-angle=gl`, `gl-egl` and `vulkan` (vulkan gives different artifacts), and
    `--disable-angle-features=enablePrecisionQualifiers`.
- Mouse input was checked by the user on 2026-11-20 (move, click, drag, wheel; no key events).
  The view needs `activeFocusOnPress: true`: with false, QtWebEngine drops every mouse event
  except the wheel on a window that never has focus.
- Audio was checked on 2026-11-20 by the PipeWire stream (`application.name` `lively-player-web`,
  node `lively-player-web`), not by ear: no stream while the player is muted from the start, a
  running uncorked stream with signal after `cmd_volume` 50 (Web Audio oscillator, Opus `<audio>`,
  `<audio>` in an iframe, and a YouTube page), the stream corked by `cmd_volume` 0 and by
  `cmd_suspend`, and running again after `cmd_volume` 50 and `cmd_resume`. QtWebEngine 6.11.2 on
  Fedora 44 reports H.264, AAC, HEVC, VP9, AV1, Opus and Vorbis as playable; YouTube served AV1 and
  Opus.
- Not verified: removal of an output while a page runs, compositors without layer-shell and
  fractional scaling.

### Phase 4b — Web wallpapers: Lively wallpapers (done)

Delivered as one pull request per part, each off `main`. All three parts are done; two things
upstream has are not part of 4b:

- `livelySystemInformation` is not planned for 4b.
- `videostream` (YouTube and other streams through mpv + yt-dlp) moved to Phase 5 on
  2026-12-09, and on to [Later](#later) on 2026-12-14: no streams for now, only video files.

#### 4b.1 LivelyProperties panel and JavaScript bridge (done)

Notes on what was built (details in [docs/ipc.md](docs/ipc.md#livelyproperties-and-the-javascript-api)):

- Copy: the user's values live in one copy per wallpaper and display,
  `~/.local/share/lively-wallpaper/library/saveData/wpdata/<wallpaper folder>/<display>/LivelyProperties.json`
  (upstream's `SaveData/wpdata`), created from the wallpaper's file when missing and merged with it
  on every start (new controls added, removed ones dropped, saved values kept while still valid).
  The wallpaper's own file is never written. The control model is in `lively.Models/LivelyControls`.
- Player: `lively-player-web` gets the copy with `--wallpaper-property` and, after every load,
  hands each value to the page with `livelyPropertyListener(name, value)` in file order; `lp_*`
  commands become single calls, and `lp_button` `IsDefault` repeats the restore. Calls run in the
  page's main world on the main frame; while suspended they are held per property (last wins, at
  most 64) and run after the resume; with no page loaded they are dropped.
- D-Bus: `GetWallpaperProperties`, `SetWallpaperProperty` (a JSON literal value),
  `ResetWallpaperProperties`, the signal `WallpaperPropertiesChanged` and the errors `NoProperties`
  and `InvalidProperty`.
- UI: a **Customise** pane on the Library page (context menu **Customise Wallpaper**, top-bar
  **Customise…**) with one control per entry; sliders, text and colors are written 300 ms after
  the last change; **Restore default**; the pane follows the daemon's signal. Colors use the
  `Avalonia.Controls.ColorPicker` package.
- Pass-through: the `Arguments` of `LivelyInfo.json` reach the player as upstream passes them
  (`--audio` → `--wallpaper-audio`); the options the core sets itself are dropped, and the core's
  own options come last and win. `--pause-event true` turns on
  `livelyWallpaperPlaybackChanged('{"IsPaused":…}')` before a freeze and after a resume.
- Tests: .NET tests for the model, the store, the arguments, the service, D-Bus and the view
  models, and real-player tests (`WebPlayerProcessTests`) for the restore, `lp_*` calls, the pause
  event and held calls. The player's Qt Core helpers are a static library with Qt Test unit tests
  (`lively-player-web-tests`), run by `ctest` in the CI Fedora job.
- Known limitations: the pane only works for a wallpaper running on the selected display (the
  primary one when none is selected); `url` wallpapers have no properties; a `folderDropdown`
  lists only the top level of its folder.

#### 4b.2 Audio data for visualizers through PipeWire (done)

Notes on what was built (details in [docs/ipc.md](docs/ipc.md#audio-data)):

- Option: `lively-player-web` takes `--wallpaper-audio [true|false]`, from the wallpaper's
  `Arguments` (`--audio`); for type `webaudio` the core adds `--wallpaper-audio true` unless the
  `Arguments` already pass `--audio`.
- Capture: a PipeWire capture stream through libpipewire on its own thread loop, node
  `lively-player-web-capture` (`application.name` `lively-player-web`), with
  `stream.capture.sink=true`, so it records the monitor of the default output and follows a change
  of the default output, and so includes the wallpaper's own sound, as upstream's WASAPI loopback
  does. It asks for F32, 48 kHz, stereo and lets PipeWire convert. The node is passive
  (`node.passive=true`): it does not keep the sink awake, gets no data while nothing plays, and
  negotiates its format only once something plays.
- Page: right after every load and again 2 s later the player asks the page's main world whether
  `livelyAudioListener` is a function; without it the capture is never started. The capture runs
  only while a page is loaded, not suspended, and listening; otherwise the stream is corked, and
  frames that arrive then are dropped. After 250 ms without a frame the page gets one all-zero
  frame, so bars settle.
- Frames: `livelyAudioListener(array)` with 128 non-negative numbers (4 decimals), about 20 per
  second (one per 50 ms of audio, as upstream's loopback buffers).
- Analysis: mirrors upstream's `NAudioVisualizerService`, as real visualizers are tuned to its
  numbers (the WebGL Fluid Simulation wallpaper reacts only above 0.4 and reads index 0 as DC).
  The newest 2048 frames interleaved as one series (L0 R0 L1 R1 …, as upstream transforms its
  interleaved buffer), a 4096-point FFT without a window, magnitudes |X| · √4800 / 4096 (upstream's
  1/√N scaling matched to its 4800-float buffer), the mean of the last two frames, then
  (m[i−1] + m[i]) / 4. Index 0 is DC, bins are 23.4 Hz wide at 48 kHz (upstream's 20 Hz), and
  values are uncapped: a full-scale tone is about 8.7. An earlier version sent normalised, shaped
  values from 0 to 1, which upstream visualizers barely reacted to.
- Build: the CMake option `LIVELY_WEB_AUDIO` (on) looks for `libpipewire-0.3` with pkg-config;
  without it the player is built with a stub that reports itself unavailable, and
  `lively.Player.Web.proj` warns with `LIVELYWEB02`. `pipewire-devel` (Ubuntu
  `libpipewire-0.3-dev`) is optional at build time; `pipewire-libs` is on every PipeWire desktop.
  The CI Fedora job installs `pipewire-devel`. Without a PipeWire server the page still loads,
  without audio data (`audio: cannot start capture: <reason>`).
- Tests: Qt Test unit tests for the FFT, the spectrum and the option (no PipeWire server needed),
  and a real-player test (`AudioListener_GetsFramesOf128Numbers`) that checks the probe, the
  capture start and, when the system plays sound, a frame of 128 numbers.
- Checked on 2026-12-09 on Fedora 44 with PipeWire 1.6.11 with a test tone on a muted sink: the
  capture node and its format, corking and uncorking on pause and resume (log), and the frames
  reaching the page (128 numbers, a 440 Hz tone peaking in its bin; about 47 per second with the
  earlier analysis). The manual check with the WebGL Fluid Simulation wallpaper and `pw-top` is
  pending.
- Left for later: checking more upstream visualizers against Windows; checking whether Plasma
  shows an audio-recording indicator while a visualizer plays.

#### 4b.3 Now-playing through MPRIS (done)

Notes on what was built (details in [docs/ipc.md](docs/ipc.md#now-playing)):

- Direction: upstream's Windows player read the media session itself. Here the daemon reads the
  session's MPRIS players and sends `lsp_nowplaying` (`Info`, or `null` when nothing plays) to the
  players of wallpapers whose `Arguments` pass `--system-nowplaying`. `NowPlayingInfo` mirrors
  upstream's `NowPlayingModel`, so the JSON matches.
- Player: `lively-player-web` takes `--wallpaper-system-nowplaying [true|false]` and calls
  `livelyCurrentTrack(data)` with one string, the compact JSON text of `Info` or `null`, which
  pages parse as they do with upstream. It keeps the last value, replays it after every load
  (after the properties restore) and holds it while suspended, like the other page calls.
- Mapping: `xesam:title`, `xesam:artist` (joined with ", "), `xesam:album`, `xesam:albumArtist`,
  `xesam:trackNumber`, `xesam:genre` and `mpris:artUrl`. Reading tolerates players that send other
  types or a single string for an array. `AlbumTrackCount` is 0, `Subtitle` is "" and
  `PlaybackType` is "Music"; missing strings are "", as upstream wallpapers concatenate them
  without checking.
- Selection: the player that most recently started playing, else `null`; a paused or stopped
  player counts as none, so pausing the last playing player gives `livelyCurrentTrack('null')`.
- Cover art: base64 without a `data:` prefix, at most 512 KiB, which keeps the message below the
  player's 1 MiB line limit. `file://` covers are read every time; `http(s)://` covers are fetched
  with a 5 s timeout, `image/*` only, and cached by URL, failures included; other schemes give
  none.
- Lifecycle: `NowPlayingService` in `lively.Core`, started by the daemon on its bus connection.
  It watches the bus only while a running wallpaper asks for the track: two match rules
  (`NameOwnerChanged` in the `org.mpris.MediaPlayer2` namespace, `PropertiesChanged` of
  `org.mpris.MediaPlayer2.Player`), `ListNames` and `GetAll` at the start, then one `GetAll` per
  player 100 ms after a change. The rules go when the last such wallpaper closes, so the daemon
  has no MPRIS traffic otherwise. A message is sent when the result changes and to a wallpaper as
  it starts.
- Tests: unit tests for the metadata mapping and the cover loader (sizes, schemes, content types,
  the cache); D-Bus tests with a fake MPRIS player under a private bus-name namespace (watching
  only while needed, a new wallpaper getting the current track, one message per change, a player
  leaving, Playing over Paused and `null` when all are paused, a wallpaper without the option,
  file covers, two wallpapers); Qt Test unit tests for the option and the string argument; a
  real-player test (`CurrentTrack_IsPassedAsJsonStringAndReplayedOnResume`) for the call, the
  held call on resume and the replay after a reload.

### Phase 4.5 — Span a web wallpaper across all monitors (done)

Decided on 2026-11-17; not part of Phase 4a. Done on 2026-12-11.

- One page rendered at the combined size of all monitors, with a window per monitor showing its
  slice, as an extra launch mode of `lively-player-web`.
- Mouse positions mapped back to the page.
- A "span" arrangement in the core layout and a way to choose it in the UI.
- Web wallpapers only.

Notes on what was built (details in [docs/ipc.md](docs/ipc.md#span-mode)):

- Core: the pseudo display `span` (`SpanDisplay`), the bounding box of all connected displays in
  logical pixels with the largest scale, never primary. `SetWallpaper`, `CloseWallpaper` and the
  properties methods take it; `GetWallpapers`, `WallpaperChanged` and `Error` use it; `GetDisplays`
  does not list it. Only `web`, `webaudio` and `url` wallpapers can span; others fail with the new
  error `NotSupported` before anything is closed.
- Replace and forget: a span wallpaper closes every per-display wallpaper and removes their layout
  entries, and a per-display wallpaper does the same to the span one, so the layout holds one
  `span` entry or per-display entries, never both. A `span` entry is restored once a display is
  connected; any change of the displays restarts the span wallpaper on the new bounding box, and
  when none is left it is closed and the entry kept.
- Launch: `--wallpaper-display span`, the bounding box as `--wallpaper-geometry`, and
  `--wallpaper-span DP-1,DP-3,DP-2` instead of `--wallpaper-output`. Log, profile and properties
  copy are kept under `span`; `span` joined the option names a wallpaper's `Arguments` cannot pass.
- Player: span mode in `lively-player-web`. The page (`WallpaperView.qml`, shared with the
  single-output mode) is rendered offscreen through a `QQuickRenderControl`, at the bounding box's
  size and the largest device pixel ratio, into one OpenGL texture; one layer-shell window per
  output draws its slice of it (`SliceItem`). Everything shares one QRhi and one GL context on the
  GUI thread, so span mode forces the basic render loop and the OpenGL scene graph API. The texture
  is a native GL texture, as the QRhi headers are only in `qt6-qtbase-private-devel` on Fedora.
  Frames are coalesced and capped at the fastest output's refresh rate. The player reports loaded
  once every slice has shown a frame; a suspend keeps the last frame without a still; a screenshot
  reads the texture back, so the thumbnail of a span wallpaper is a panorama. A change of the
  outputs ends the player (`outputs changed`) and the daemon starts it again.
- Input: pointer events of each slice window go to the page, moved by the output's place in the
  bounding box (`SpanLayout::toPage`). The keyboard never reaches the page; touch is not forwarded.
- UI: the Library page's Display box ends with **All displays (span, 7040x1440)**; Set, Close and
  Customise act on `span`, and the status texts say "all displays (span)".
- Tests: .NET tests for `SpanDisplay`, the arguments, the service (replace and forget, restore,
  display changes, `NotSupported`), D-Bus and the view model; Qt Test unit tests for
  `--wallpaper-span` and `SpanLayout`; a real-player test (`SpansAllOutputs`).
- Measured on 2026-12-11 at 7040x1440: the player's main process takes about 8 % of a core with a
  simple animated page (5.5 % on one output). A full-size readback encoded as PNG took 435 ms, a
  960 pixels wide JPEG about 120 ms.
- Left for later: mixed and fractional scales and device pixel ratios other than 1 are untested
  (mixed ratios render at the largest and downscale the other slices); touch input is not
  forwarded; `DisplayMonitor` `Width`/`Height` are mode pixels while `X`/`Y` are logical, so the
  span geometry divides by the integer scale, and a logical size in the model would suit fractional
  scales better.

### Phase 5 — Library and app features (done)

Decided on 2026-12-14. Delivered as one pull request per part, each off `main`, in the order below.
`videostream` wallpapers and localization are not part of Phase 5; they moved to [Later](#later) on
2026-12-14.

#### 5.1 Library actions (done)

Notes on what was built (details in [docs/ipc.md](docs/ipc.md#wallpaper-packages)):

- D-Bus: `ImportPackage(path) → folder`, `ExportWallpaper(folder, path)`, `DeleteWallpaper(folder)`
  and the signal `WallpaperDeleted(folder)`. No new error names: import failures are
  `ImportFailed`, a folder that is not a library wallpaper is `WallpaperNotFound`, a failed export
  or move is `Failed`.
- Import (`PackageImporter`): a `.zip` with one `LivelyInfo.json` at its top level (any letter
  case; two that differ only in case are refused), as upstream exports them. At most 20 000 entries and 8 GiB once extracted (checked from the
  headers, and the bytes counted again while extracting, so a header that lies is caught too);
  encrypted entries and entries that would land outside the folder are refused. The package is
  extracted into a hidden `library/wallpapers/.import-<id>`, checked, and renamed to a folder named
  after its title; on any failure the work folder is removed. Accepted types are the ones the
  players show (`video`, `gif`, `web`, `webaudio`, `url`); the others are refused with a message
  that names the type. File wallpapers need a relative `FileName` of a file in the package (no
  `IsAbsolutePath`); `url` wallpapers an http(s) address without credentials. A missing thumbnail
  or preview is dropped from `LivelyInfo.json` (web wallpapers then get one when they first run),
  an empty title becomes the zip's name. A zip whose `LivelyInfo.json` is one folder down (GitHub's
  "Download ZIP") is refused with a message that names the folder. Library scans now skip hidden
  folders.
- Export (`PackageExporter`): the folder's files at the zip's top level (symbolic links skipped),
  written to a hidden temporary file next to the target and renamed over it. An absolute-path
  video or GIF wallpaper gets its file (and a `LivelyProperties.json` beside it) and a relative
  `LivelyInfo.json` in the zip; the library folder is not changed. An absolute-path web page is
  refused, as its other files are unknown.
- Delete (`WallpaperDeleter`): only folders with a `LivelyInfo.json` directly in
  `library/wallpapers` or `library/saveData/wptmp`. The folder is first renamed to a hidden
  `.delete-<id>`, so it cannot be set or restored meanwhile; then the wallpaper service closes it
  on every display (span included, normal `WallpaperChanged(display, "")`) and drops it from the
  layout (also entries of unplugged displays), its `saveData/wpdata/<folder>` copies are removed,
  the folder is deleted (a symbolic link loses the link only) and `WallpaperDeleted` is sent, also
  when a step after the rename failed. A `SetWallpaper` that waited for its turn meanwhile fails
  with `WallpaperNotFound`. At start the daemon sweeps the `.import-*` and `.delete-*` folders
  that a crash or a failed removal left behind.
- UI: `.zip` files go to `ImportPackage` (Import… dialog, `lively pack.zip`, `Open`); drag and drop
  onto the library with an overlay (files and folders as Import…, dropped http(s) text or URIs as
  Add URL); the tile's context menu has About (a flyout with title, author, description, licence,
  contact, type and folder), Set, Customise, Open File Location
  (`org.freedesktop.FileManager1.ShowItems`, `xdg-open` on the folder as fallback), Export Lively
  .zip… (save dialog, default name = folder name) and Delete Wallpaper… (confirmation flyout; the
  tile goes on `WallpaperDeleted`), all disabled without a selection, Export and Delete also while
  the daemon is not reachable. "Preview Wallpaper" is gone
  (the preview comes to the tile in 5.2). The sidebar tabs are "Library" and "About".
- Tests: importer (valid packages of each type, missing or nested `LivelyInfo.json`, traversal and
  absolute entries, every refused type, size and entry caps, name clash, clean-up on failure and
  cancellation, encrypted entries, two `LivelyInfo.json`), exporter (round trips, absolute-path
  wallpapers, url, links, failures), delete (running and span wallpapers closed, layout entries
  dropped, wpdata removed, symbolic links, folders outside the library or in a sibling folder,
  hidden or missing refused, failures after the rename, a set queued behind a delete), the sweep,
  D-Bus (with the order of the signals) and the view model (zip routing, drop targets, delete,
  export, Open File Location, `WallpaperDeleted`).
- Left for later: no progress or cancel for long imports and exports (busctl needs `--timeout`);
  an import running when the daemon stops is not cancelled (its work folder is swept at the next
  start); the properties copies are kept
  by folder name, so deleting a wallpaper also removes the copies of a same-named folder in the
  other library folder; the launcher's MIME types do not include `application/zip`.

#### 5.2 Animated tile preview (done)

Notes on what was built:

- UI: a tile plays its wallpaper's preview (`Preview` in `LivelyInfo.json`, a GIF or animated WebP)
  over the thumbnail while the pointer is over it, and frees the frames when it leaves. The
  `AnimatedPreview` control (`Views/Controls`) decodes off the UI thread with SkiaSharp's `SKCodec`
  (the copy Avalonia ships; no new package), composes each frame over the one it depends on
  (disposal methods keep, restore background and restore previous), scales it to cover the tile in
  device pixels (never up) and keeps only the scaled frames, at most 64 MiB per preview (scaled
  down further when more), 1000 frames, from pictures of at most 2048×2048 pixels (each frame is
  composed at full size first, in up to two 16 MiB buffers). It decodes once the tile has its
  size, and again when the size changes. Frame durations as stored, but 10 ms or less is 100 ms,
  as in Chromium and Firefox; the loop count is honoured (no loop extension plays once and stays
  on the last frame). Leaving mid-decode cancels it. A file that cannot be played is logged once
  (until it changes) and the thumbnail stays; other failures (memory, I/O) are logged and the next
  hover tries again. `LibraryViewModel.AnimatedPreviews` turns hover previews off for every tile;
  5.3 ties it to the setting.
- `VideoImporter` makes `preview.gif` after the thumbnail: 4 s from the thumbnail's position,
  15 fps, cut around the centre to the tile's 272:153 (what the tile shows of it anyway) and
  scaled down to at most 272×153, never up (a 3840×64 video gives 114×64), one ffmpeg run with
  `palettegen` (`stats_mode=diff`) and `paletteuse` (Bayer dithering, `diff_mode=rectangle`),
  looping for ever. A failure, or a file over 4 MiB, is logged, the file removed and `Preview`
  stays `null`; the import still succeeds. Exported packages
  carry it, as it is in the folder. `ImportVideo` on the bus is unchanged.
- Tests: importer (arguments, output sizes with the real ffmpeg, failure, missing output, size cap,
  exception, cancellation), `LibraryModel`
  preview paths (relative, old absolute-path wallpapers, missing), export round trip with a
  preview, the decoder against GIFs written by the tests (durations, loop counts, partial frames,
  each disposal method, transparency, scaling, truncated, broken, other formats, size limit, frame
  limit, cancel) and
  against a preview made by the real ffmpeg, frame timing, and the view model switch.
- Left for later: video wallpapers imported before 5.2 have no preview (re-import them); web
  wallpapers get none (only packages that bring one); the decoded frames are not cached, so each
  hover decodes again (10–40 ms for a 4-second, 272-pixel preview).

#### 5.3 Settings page (done)

Notes on what was built (details in [docs/ipc.md](docs/ipc.md#settings-json)):

- UI: a Settings tab between Library and About with **Start at login** (`Startup`; the daemon
  writes or removes its autostart entry), **Show tray icon** (`ShowTrayIcon`, new, on by default;
  used by the tray icon of 5.4), the wallpaper volume (bound to the library's `WallpaperVolume`, so it
  and the toolbar slider are one value with one 300 ms debounce) and **Animated previews**
  (`AnimatedPreviews`, new, on by default; `LibraryViewModel.AnimatedPreviews` follows it). Language
  stays hidden. The controls are disabled until the settings were read and while `lively-daemon`
  does not own its bus name; the page says why. The volume slider is also disabled while the
  library cannot write the volume.
- `SettingsModel` gets the two new properties with `true` initializers, so a `Settings.json` or a
  `SetSettings` JSON without them gives `true`.
- D-Bus: a signal `SettingsChanged(s settings)` with the new settings JSON (the text `GetSettings`
  returns), sent after every successful `SetSettings`, also when nothing changed, and not for a
  failed one. `JsonSettingsService` raises its event while it holds a replace lock, so the signals
  come in the order of the replacements. `CoreClient` has a `SettingsChanged` event, and an
  `AvailableChanged` event that follows the owner of the daemon's bus name.
- One `SettingsStore` in the UI holds the core's settings for both pages. Writes run one at a time
  (`GetSettings`, change one setting, `SetSettings`), so the pages do not undo each other's
  changes. It follows `SettingsChanged`, but not while it reads or writes or within 250 ms after:
  the echo of its own last write is dropped, and any other signal in that time makes it read the
  settings again afterwards. A volume waiting for its debounce or being written, or a switch
  being written, is not moved by the core's settings meanwhile; after a failed write it goes back
  to the core's value. When the bus name loses its owner the Library page is disabled too; when it
  gets an owner again (a restarted daemon) the library reads everything again, and the store the
  settings.
- Review fixes: the echo of a write is recognised once (the same JSON again, or the JSON of a
  failed write, counts as another client's change); an update with nothing to write still takes
  what it read; `JsonSettingsService` saves before it takes new settings, so a failed save changes
  nothing; the daemon applies the settings' volume as it is when the wallpaper gate is free, so
  changes made while a wallpaper loads end at the last one.
- Tests: defaults of the new settings (new file, old file without them, `SetSettings` without
  them), the order of the settings events, the D-Bus signal (every call, a no-op too, not for
  invalid JSON, the same JSON as `GetSettings`), `AvailableChanged` when the server goes and comes
  back, the store (load, serialized writes, echo dropped, other signals read again, echo window,
  daemon gone and back), the library following the settings (volume, animated previews, a pending
  slider not moved) and the settings view model (load, each switch written, volume shared, signals
  from other clients, a switch not flipped back during its write, failed writes, no daemon,
  daemon gone and back).
- Left for later: a write is still read-then-replace, so a change another client makes between
  the two calls is lost; a daemon from before 5.3 that is still running drops the new settings
  until it is restarted.

#### 5.4 Tray icon in the daemon (done)

Notes on what was built (details in [docs/ipc.md](docs/ipc.md#tray-icon)):

- `lively.Core/Tray`: a StatusNotifierItem (`org.kde.StatusNotifierItem` at `/StatusNotifierItem`)
  and its menu (`com.canonical.dbusmenu` at `/MenuBar`, version 3), served on the daemon's
  connection by handlers generated from new interface XML in `lively.Ipc/dbus-xml` (the generator
  handles dbusmenu's `(ia{sv}av)`: the nesting is inside the `av` variants). Item: category
  `ApplicationStatus`, id `io.github.lively_linux.Lively`, title "Lively Wallpaper", status
  `Active`, `IconName` `io.github.lively_linux.Lively`, a tooltip that says whether the wallpapers
  play, are paused or none is set (`NewToolTip` on a change), `ItemIsMenu` false. Left click
  (`Activate`) opens the UI; `ProvideXdgActivationToken` is kept for it; middle click, `ContextMenu`
  and the wheel do nothing.
- Menu: Open Lively (1), Pause wallpapers / Resume wallpapers (2), Close all wallpapers (3,
  disabled while no wallpaper runs), a separator (4), Quit (5, as Core1 `Quit`). The ids are fixed;
  on pause, resume and wallpaper changes the daemon sends `ItemsPropertiesUpdated` for the entries
  that changed. Clicks reply at once and run the action on the thread pool.
- Shown while `ShowTrayIcon` is true, following `SettingsChanged`. Showing takes a bus name of its
  own (`org.kde.StatusNotifierItem-<pid>-<n>`, a new `<n>` each time) and registers it with
  `org.kde.StatusNotifierWatcher`; hiding releases the name and removes the objects, because a
  watcher only drops an item whose bus name lost its owner, and the daemon keeps its connection
  and `io.github.lively_linux.Daemon`. The watcher's name is followed and the item registers again
  with every new owner (in Plasma 6 the watcher is a kded6 module, so after a kded6 restart; a
  plasmashell restart does not change it); without a watcher the daemon logs it once and waits.
- Open Lively: `org.freedesktop.Application.Activate` (with the activation token) when the UI owns
  its bus name (checked with `NameHasOwner`), else the `lively` next to `lively-daemon` is started
  with the token as `XDG_ACTIVATION_TOKEN`; a daemon that runs as a systemd unit starts it in a
  scope of its own (`systemd-run --user --scope`), so the UI outlives the daemon's unit.
- Icon: `--install-user` also copies the PNG to `~/.local/share/icons/hicolor/256x256/apps`
  (`--uninstall-user` removes it); the build ships it as `icons/hicolor/256x256/apps` next to the
  daemon (and the UI), which `IconThemePath` names, so builds that are not installed show it too.
  The Settings page's tray switch describes the icon.
- Tests: the menu (ids, labels, types, enabled states, separator, `GetLayout` depth and property
  filter, the entries that change), the menu handler's events (each click, other events, unknown
  ids), the item and menu on the bus against a fake watcher that behaves like Plasma's (properties,
  layout, registration with an own name, a watcher that starts later or is restarted, hiding and
  showing with the setting, the pause label and tooltip, Close all enabled, clicks, Activate with
  the token), Open Lively (UI running with and without a token, not running, no executable) and the
  installed icon.
- Review fixes: the item's calls run one at a time in order, so `Activate` finds the token
  Plasma sends just before it; the first show runs in the background, so a slow tray does not delay
  the daemon's start; a setting changed during start is not lost; hiding always removes the
  objects, also when releasing the name fails; a `systemd-run` that fails at once is logged and the
  UI started directly, a missing one is warned about, and the UI no longer inherits the daemon's
  unit variables; `GetGroupProperties` with no ids returns every item. The UI hands the activation
  token of `Activate`/`Open`, and the one it was started with, to the X11 window manager
  (`_NET_STARTUP_ID` and the startup-notification `remove` message) before it raises its window.
- Left for later: no `IconPixmap` (it would need a PNG decoder in the daemon); whether KWin raises
  the UI's XWayland window with an XDG activation token passed this way is not verified; a daemon
  without the UI next to it (run from `lively.Daemon/bin`) cannot start the UI and logs why.

### Phase 6 — Power rules (done)

Decided on 2026-12-16: only the power rules, with pause as the only action (no closing of players
to free memory). The window rules and the idle and lock rules moved to [Later](#later).

Notes on what was built (details in [docs/ipc.md](docs/ipc.md#power-rules)):

- Pause reasons: the wallpaper service keeps automatic pause reasons (strings, `battery` and
  `power-saver`, so that later rules add names without a new API) apart from the user's pause.
  `IsPaused`, `SetPaused`, `GetPaused`, `PausedChanged` and the tray's Pause/Resume stay the user's
  pause; the players are suspended while the user's pause or any reason is active, and
  `cmd_suspend`/`cmd_resume` are sent only when that changes. New players start paused, and a web
  wallpaper's thumbnail is asked for when both are over.
- `lively.Core/Power`: `DBusPowerMonitor` on a system bus connection of the daemon's own follows
  `OnBattery` of `org.freedesktop.UPower` and `ActiveProfile` of
  `org.freedesktop.UPower.PowerProfiles` (`power-saver`), or of `net.hadess.PowerProfiles` while the
  first name has no owner. Names are followed through `NameOwnerChanged`, values through the
  `PropertiesChanged` of the name's owner only, and read with `Properties.Get` at start, for every
  new owner and for an invalidated value; events are handled by one loop, with a generation per name
  so that an older read never wins, and the state waits for reads that are on their way. A missing service counts as false, is logged once and is picked up when it starts.
  `PowerPauseRules` turns the settings and the power state into the reasons, one update at a time
  with the latest values, and logs each change.
- Settings: `PauseOnBattery` and `PauseInPowerSaver`, both off by default (upstream's
  `BatteryPause` and `PowerSaveModePause` default to ignore), also for older files and a
  `SetSettings` JSON without them.
- D-Bus: `GetAutoPause() → as` and the signal `AutoPauseChanged(as)`, sent only on a change;
  `CoreClient` has `GetAutoPauseAsync` and an `AutoPauseChanged` event. Trimmed XML of the UPower
  and power-profiles interfaces is in `lively.Ipc/dbus-xml` for the tests' fake services.
- Daemon: the power rules start in the background; the restore waits for their first state (at
  most 10 s), so wallpapers restored on battery start paused. Without a system bus the daemon warns
  and runs without them. They stop before the wallpapers close.
- Tray: the tooltip says "Paused: on battery", "Paused: power saver" or both while a reason is
  active and the user has not paused; the menu is unchanged.
- UI: the Settings page has a **Power** section with **Pause on battery** and **Pause in power-saver
  mode**, written like the other switches. The Library page shows "Paused while on battery", "…
  in power-saver mode" or both next to its pause button, from `GetAutoPause` on (re)connect and
  `AutoPauseChanged`; a daemon from before Phase 6 (no `GetAutoPause`) gives no note instead of
  a failed connect.
- Tests: the reasons in the wallpaper service (pausing, combined with the user's pause, new players,
  the thumbnail on the combined resume, events only on a change, `PausedChanged` untouched), the
  monitor on the session bus against fake UPower and power-profiles services under the real names
  (first read, `PropertiesChanged`, an invalidated value, a service that starts later, a restarted
  service, the `net.hadess` fallback, no service, a forged signal from another connection, dispose
  during the start), the rules (settings
  × state, a setting switched while on battery, both reasons), the settings defaults, D-Bus, the
  tooltip and the two pages.
- Left for later (the last four items take in findings from the review of PR 14, deferred on
  2026-12-16):
  - On a laptop the battery rule has only been tested against a fake UPower.
  - A lost system bus connection is not noticed, logged or reconnected. The match callbacks in
    `DBusPowerMonitor.cs` ignore the closed-connection case, and the reasons stay as they were.
    Wallpapers paused by a rule then stay paused, because Resume does not clear a rule; only turning
    the setting off or restarting the daemon helps. A fix could watch the connection's
    `DisconnectedAsync`, clear the reasons and log it.
  - A `NameOwnerChanged` that says a name left is dropped when it comes during the first
    `GetNameOwner`. `OnOwnerChanged` returns early when the new owner equals `source.Owner`, which
    is still null then. The stale lookup reply is then taken, so the dead owner is kept and the value
    is false; for the profiles source the `net.hadess` fallback is not used until the name gets a new
    owner. A fix: while the lookup is pending, treat every `NameOwnerChanged` as newer. It needs the
    service to exit within milliseconds of the daemon's start; power-profiles-daemon and tuned-ppd
    own both profile names on one connection.
  - A failed or timed-out `GetNameOwner` or `Properties.Get` (5 s, `CallTimeout`) is not retried.
    The source stays false until the next `PropertiesChanged` or owner change. For example, a daemon
    started on battery whose upowerd answers late lets wallpapers play until the next plug or
    unplug. Also, a failed read after an invalidated value takes false, although the comment in
    `OnPropertiesChanged` says the old value is kept meanwhile.
  - The Library page's automatic pause note can be stale after a reload. In
    `LibraryViewModel.cs`, the `GetAutoPause` reply and an `AutoPauseChanged` sent just after it
    reach the UI thread by different routes, so the older reply can win; `IsPaused` has the same
    pattern. It needs the reasons to change during `InitializeAsync`.

### Phase 6.5 — Close to system tray (done)

Decided on 2026-12-18.

The daemon and the UI feel too disconnected. With the tray icon off, the daemon can run all session
with no window and nothing on screen.

- **Show tray icon** (`ShowTrayIcon`): the switch is hidden on the Settings page, and the code that
  uses the setting is commented out. Whether this upstream (Windows) setting makes sense on Linux is
  not decided yet. The property stays in `SettingsModel`, so existing `Settings.json` files still
  load.
- **Close to system tray** (`CloseToTray`, new, on by default): a switch on the Settings page. While
  it is on, closing the UI window leaves the daemon, the wallpapers and the tray icon running, as
  today.
- Tray icon: the daemon shows it whenever it runs.
- Closing the UI window with Close to system tray off: the UI calls Core1 `Quit` before it exits.
  - The daemon closes the wallpapers, keeps the layout and exits, as `Quit` does today, so the
    wallpapers come back on the next start.
  - A UI crash is not a close and leaves the daemon running.
- Quit: the tray's Quit, or any Core1 `Quit`, also closes an open UI window, so Quit ends Lively.
  Today the UI stays open with its pages disabled.
- Start at login: unchanged. The autostart entry starts only `lively-daemon`, so no window opens,
  and the tray icon is visible.
- One pull request.
- This changes what [5.3](#53-settings-page-done) and [5.4](#54-tray-icon-in-the-daemon-done) say
  about `ShowTrayIcon`: the **Show tray icon** switch, and the icon shown only while the setting is
  true.

Notes on what was built (details in [docs/ipc.md](docs/ipc.md#single-instance)):

- Settings: `CloseToTray`, on by default, also for older files and a `SetSettings` JSON without it.
  `ShowTrayIcon` stays in `SettingsModel` and in the JSON; its doc says it is not used.
- `ShowTrayIcon` is commented out, each place marked "Phase 6.5", so it can come back by
  uncommenting: in `TrayIcon` (the read at start, the `SettingsChanged` subscription and the read in
  its handler; `wanted` is always true) and on the Settings page (the switch row in the XAML and the
  view-model property). Showing, hiding and following the watcher are unchanged; dispose still hides
  the icon.
- D-Bus: a new signal `Quitting`, without arguments. `DaemonService.StopAsync` sends it first, before
  the tray icon, the power rules and the wallpapers close, through `CoreDBusServer.EmitQuitting`,
  which only queues the message and logs a failure. Every orderly stop goes through `StopAsync`:
  Core1 `Quit`, the tray's Quit (`StopApplication`) and SIGTERM. The bus name is released last, so a
  client gets `Quitting` before the name loses its owner. A crash or SIGKILL sends nothing.
  `CoreClient` and `ICoreClient` have a `Quitting` event.
- UI: a **Close to system tray** switch in the General section, where **Show tray icon** was,
  written like the other switches. `App` follows the main window's `Closing` event:
  `CloseBehavior.QuitsDaemon` says yes only for `WindowCloseReason.WindowClosing` (the title bar,
  Alt+F4, the task bar, or the client-side close button, which calls `Close()`), while the
  `SettingsStore` has the settings and `CloseToTray` is false. Then `App.OnExit` calls `Quit` on the
  thread pool and waits at most 2 s for the reply, before it disposes the client as before; a
  failure is logged and the UI exits anyway.
- UI on `Quitting`: `App` posts `desktop.Shutdown()` to the UI thread. In Avalonia 12.1.6 that closes
  the window with `WindowCloseReason.ApplicationShutdown` (checked in the source: a title-bar close
  on X11 reports `WindowClosing`, `Shutdown()` reports `ApplicationShutdown`, a session end
  `OSShutdown`), so the UI never calls `Quit` back. A `Quitting` that comes while the UI already
  exits is ignored.
- Tests: the close decision for every close reason, with the core available or not, the settings
  unknown and `CloseToTray` on or off; the `CloseToTray` defaults; the Settings page switch (load,
  write keeping the other settings, a change from another client, a failed write); the tray icon
  shown with `ShowTrayIcon` false and not hidden by a settings change (the two tests of the setting
  are skipped, so they still build); `Quitting` before the name goes, on `Quit` over the bus and
  from a real `lively-daemon` on `Quit` and on SIGTERM.
- Review fixes:
  - A UI started while the daemon stops no longer stays disabled. The daemon marks itself stopping
    just before it sends `Quitting`, and a new Core1 method `GetStopping` returns that.
    `DaemonLauncher` asks an owner of the name at its unique name (never activated); one that is
    stopping gets up to 15 s to release the name, and then a daemon is started as usual. A daemon
    without the method counts as not stopping. The name is still released last, only now before
    the Core1 object is removed, so `GetStopping` answers until the name goes.
  - `CoreClient.QuitAsync` builds its message itself, with `NO_AUTO_START` (the generated proxy
    sets no flags): a daemon that just went is not started by activation only to quit.
  - The close decision moved to `App.OnExit`. It first waits at most 1 s for settings writes that
    are still pending, running the UI thread's queued jobs meanwhile (the writes continue there),
    then decides with `SettingsStore.Intended`: the settings with the changes of the pending writes
    applied to a copy. A failed write is no longer pending, so the value before it counts.
  - docs/ipc.md: where a session ends by asking windows to close, a logout counts as the user's
    close and quits the daemon with **Close to system tray** off; that is harmless. No logout
    detection was added.
  - Tests: the launcher against Core1 servers under a test name (stopping, then gone: a new one is
    started; stopping and staying: failure; running; an owner without `GetStopping`), `GetStopping`
    already true for a client that gets `Quitting`, a real daemon quit with a player that takes 2 s
    to close (the dummy's new `--dummy-close-delay`, passed on from `LivelyInfo.json`) and a new one
    activated during its stop, `Quit` with no owner on a private `dbus-daemon` whose activation file
    leaves a mark (`PrivateBus`: activation on the session bus could start the user's installed
    daemon), the store's pending writes (`Intended`, `WaitForWritesAsync`, a failed write) and the
    close decision with a pending or failed write.
  - Second review:
    - A daemon whose stop ends while the launcher asks `GetStopping` answers `UnknownMethod`
      (its object removed after the name), or the bus answers `NoReply` (its connection closed
      first). Both used to count as running, with no daemon left. After an error the launcher now
      checks whether the owner changed (in the watcher, which has the `NameOwnerChanged` that the
      bus sends first, then with `GetNameOwner` in case a bus sends them the other way round), and
      when it did, starts a daemon as usual. Tests: an owner that releases the name and then
      answers `UnknownMethod`, and one that closes its connection without an answer.
    - `Quit` replied before the daemon was marked stopping, which only happened in the host's
      `StopAsync`, so for a few milliseconds a client with the reply could still get `GetStopping`
      false. Core1 `Quit` now marks the daemon and sends `Quitting` before its reply; the tray's
      Quit does the same before it stops the host, and SIGTERM still does it at the top of
      `StopAsync`. Only the first of these marks and sends, so `Quitting` goes out once. Tests:
      `GetStopping` is true and `Quitting` was seen when the `Quit` reply arrives, and a second
      mark sends nothing.
    - The test of `Quit` with no owner took 25 s: its activation file only touched a mark and
      exited 0, and dbus-daemon waits for such a service until its activation timeout. The file
      now touches the mark and exits 1, so the activation fails at once (`Spawn.ChildExited`).
    - The exit's wait for settings writes caught `InvalidOperationException` around
      `Dispatcher.RunJobs`, which also rethrows whatever a queued job throws: an unrelated job's
      `InvalidOperationException` ended the wait, and any other type escaped the exit and skipped
      `Quit`. During the wait a `Dispatcher.UnhandledException` handler now logs a job's exception
      and marks it handled, so the wait goes on; the wait runs only on the UI thread
      (`CheckAccess`, as `RunJobs` does not check), and whatever `RunJobs` still throws (processing
      disabled) is logged and ends the wait. Not tested automatically (Avalonia's dispatcher).
- Not tested automatically: the UI's own exit on `Quitting`, its wait for pending writes and its
  `Quit` on close (Avalonia's lifetime in `App`); that is the manual test.
- Manual test fixes:
  - Open Lively did nothing once the window was closed to the tray, when the running daemon was
    the one in `lively.Daemon/bin/…` (named by the activation file or the autostart entry): the UI
    was looked for only next to the daemon. `UiExecutableResolver` now falls back to the program of
    the installed launcher (`$XDG_DATA_HOME/applications`, then each `$XDG_DATA_DIRS/applications`;
    `ExecLine.ParseDesktopEntry` reads `Exec=` per the Desktop Entry spec, the inverse of the
    installer's quoting), then to `lively` on PATH. Tests: the parser (quoting, escapes, field codes,
    invalid lines, the round trip with the quoting) and the resolve order.
  - When no UI is found or it cannot be started, the daemon shows a desktop notification
    (`DesktopNotifier`, a proxy of `org.freedesktop.Notifications` from `dbus-xml`) saying to run
    `lively-daemon --install-user` from the UI's build folder; without a notification server that
    is only logged. `UiProcessStarter.StartAsync` now says whether the UI started. Tests: the
    notification for a missing and for an unstartable UI, over the bus to a fake server, and
    without a server.
  - After a logout and a new login the wallpapers did not come back: the activated daemon ran as a
    transient unit of the systemd user manager, which outlives the logout, so it kept the bus name
    without a compositor. `--install-user` now also writes the user unit
    `io.github.lively_linux.Daemon.service` (`PartOf=` and `After=graphical-session.target`,
    `Type=dbus`, `KillMode=mixed`; template in `data/systemd/`), the activation file names it with
    `SystemdService=` and keeps `Exec=`, and install and uninstall run `systemctl --user
    daemon-reload` when the manager reads the unit's folder. The quoting moved to `ExecLine`, with
    systemd's rules as a third syntax. An existing install must run `--install-user` again. Tests:
    the unit and activation file written and removed, the systemd quoting, the reload decision, and
    a real daemon that keeps its layout on SIGTERM and whose successor restores it.
  - Wallpapers whose players died with the compositor were never started again: the display list
    was the same once a compositor was back. The Wayland display manager keeps a connection of its
    own open (`WaylandCompositorWatch`) to notice a compositor that exited even when KWin's wrapper
    restarts it within a poll, and after that or a failed enumeration the next good enumeration
    raises `DisplaysChanged` with a new `CompositorGeneration`, which restores. An unexpected exit
    also refreshes at once and restores when the generation is no longer the one the player
    started under, as that event can come while the dying player is still listed. A crash under the
    same compositor stays stopped. Tests: the forced event after a failure or a new watch
    connection, the watch against a socket that closes and comes back, and the service's restore
    in each order, paused while auto-paused, not after a plain crash, not during shutdown.
  - Review:
    - The notification body is escaped (`&`, `<`, `>`, `&` first): Plasma advertises
      `body-markup`, so the hint's `<configuration>` was taken as a tag, and a program path with
      `<` or `&` would have been too. The hint now names `bin/Debug/net10.0 or bin/Release/net10.0`.
      Test: the body of a fake server's notification for a path with `<`, `>` and `&`.
    - `ExecStart=` doubles `$` only in the arguments: systemd substitutes no variables in the
      program's path, so `$$` there named a program that does not exist (checked with
      `systemd-analyze --user verify` on scratch units). `%%` stays in every word. Tests: a program
      path and arguments with `$` and `%`.
    - A player that survives a compositor restart keeps the generation it started under, so its
      first own crash afterwards is restarted once. Documented, not changed: moving survivors to the
      new generation when `DisplaysChanged` is handled is not race-free, as a player that died with
      the compositor can still be listed then, and a wrong guess would leave a wallpaper stopped.

### Phase 7 — More desktops

- `lively-player-mpv` on other `wlr-layer-shell` compositors (Hyprland, Sway, COSMIC, niri):
  test and fix; GNOME Shell extension; X11.
- Option: a Plasma wallpaper plugin as an icon-friendly KDE backend (could also ship in Phase 8).
  For web wallpapers the preferred design (2026-11-20, to be revisited) keeps Chromium out of
  plasmashell: the player renders offscreen and sends frames (shared memory first, then dmabuf
  or PipeWire) to a thin wallpaper plugin, which sends mouse events back from a non-consuming
  event filter. waywallen-display (MIT) does this and is the reference. Running the
  `WebEngineView` inside plasmashell was rejected because a Chromium hang or crash would take
  the desktop and panels with it.

### Phase 8 — Packaging and release

- Flatpak or AppImage plus RPM/AUR; the Plasma plugin ships separately from any sandbox.
- Release CI, user documentation, and a note on upstream issue #220.

### Later

Not scheduled; moved out of Phase 5 on 2026-12-14 and out of Phase 6 on 2026-12-16.

- `videostream` wallpapers (YouTube and other streams through mpv + yt-dlp).
- Localization of the UI, and the language setting with it.
- Window rules: pause **all displays** while a fullscreen or maximized app shows, or a chosen app
  has the focus (decided 2026-12-16: no per-display setting). On KDE through
  `org_kde_plasma_window_management` (KWin 6.8.2 gives it, v21, to an ordinary client); a new
  automatic pause reason next to `battery` and `power-saver`.
- Idle and lock rules: pause while the session is idle (`ext_idle_notifier_v1`, also given by
  KWin 6.8.2) or locked (logind's `LockedHint`).
- Per-app rules (upstream's app rules) stay out.
