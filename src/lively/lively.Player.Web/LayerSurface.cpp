#include "LayerSurface.h"

#include <LayerShellQt/Window>

using namespace Qt::StringLiterals;

void configureWallpaperLayer(QWindow *window, QScreen *screen)
{
    auto *layer = LayerShellQt::Window::get(window);
    layer->setLayer(LayerShellQt::Window::LayerBackground);
    layer->setAnchors({LayerShellQt::Window::AnchorTop, LayerShellQt::Window::AnchorBottom,
                       LayerShellQt::Window::AnchorLeft, LayerShellQt::Window::AnchorRight});
    layer->setExclusiveZone(-1);
    layer->setScope(u"lively-wallpaper"_s);
    layer->setKeyboardInteractivity(LayerShellQt::Window::KeyboardInteractivityNone);
    layer->setActivateOnShow(false);
    layer->setScreen(screen);
}
