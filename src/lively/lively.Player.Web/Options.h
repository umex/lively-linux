#pragma once

#include <QSize>
#include <QString>
#include <QStringList>
#include <QUrl>

// Command line of lively-player-web (docs/ipc.md, "Launch").
//
// --wallpaper-url <absolute path, file: URL or http(s) URL> is required, and --wallpaper-output or
// --wallpaper-display names the output. --wallpaper-span <name>[,<name>...] shows one page across those outputs
// instead (span mode), and then neither is needed; the names are trimmed, and an empty or repeated one is an error.
// --wallpaper-geometry <W>x<H>, --wallpaper-type, --wallpaper-volume <0-100> (default 0, muted),
// --wallpaper-backend, --wallpaper-desktop, --wallpaper-property <path>, --wallpaper-pause-event [true|false],
// --wallpaper-audio [true|false], --wallpaper-system-nowplaying [true|false], --web-log <path> and --web-profile
// <dir> are optional. A flag without a value (the next token starts with "--" or there is none) is true; true/1 and
// false/0 in any case, other values give a warning and false. Unknown --wallpaper-* options are ignored (their value
// too, when the next token does not start with "--"); other unknown arguments are reported in warnings.
struct Options
{
    QString source;  // --wallpaper-url as given
    QUrl url;        // what the page loads
    bool remote = false;  // http(s) or a "url" wallpaper: reports loaded when shown, retries failed loads
    QString type;
    QString display;
    QSize geometry;  // empty when not given
    int volume = 0;
    QString backend;
    QString output;  // defaults to display
    QStringList span;  // --wallpaper-span: the outputs of span mode in the given order; empty: one output
    QString desktop;
    QString propertyPath;     // the display's copy of LivelyProperties.json; empty: none
    bool pauseEvent = false;  // call livelyWallpaperPlaybackChanged on suspend and resume
    bool audio = false;       // --wallpaper-audio [bool]: send audio data to livelyAudioListener
    bool nowPlaying = false;  // --wallpaper-system-nowplaying [bool]: pass now-playing info to livelyCurrentTrack
    QString logPath;
    QString profilePath;  // empty: off-the-record profile
    QStringList warnings;
    QString error;  // set when the arguments are unusable

    static Options parse(const QStringList &args);
};
