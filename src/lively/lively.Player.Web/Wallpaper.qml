import QtQuick
import QtWebEngine

// The wallpaper surface of one output: a window that shows WallpaperView. Player (C++) places the window on its
// output as a layer-shell background surface and shows it.
Window {
    id: root

    required property Player player
    required property WebEngineProfile profile

    color: "black"
    flags: Qt.FramelessWindowHint | Qt.WindowDoesNotAcceptFocus
    visible: false

    WallpaperView {
        anchors.fill: parent
        player: root.player
        profile: root.profile
    }
}
