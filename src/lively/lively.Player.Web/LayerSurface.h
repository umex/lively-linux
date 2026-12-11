#pragma once

class QScreen;
class QWindow;

// Makes window a wallpaper surface on screen: a layer-shell background surface anchored to all edges, under
// everything, that never takes keyboard focus. Must be called before the platform window exists, i.e. before
// show().
void configureWallpaperLayer(QWindow *window, QScreen *screen);
