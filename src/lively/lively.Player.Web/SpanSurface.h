#pragma once

#include "SpanLayout.h"

#include <QElapsedTimer>
#include <QImage>
#include <QList>
#include <QObject>
#include <QOffscreenSurface>
#include <QPointer>
#include <QTimer>

#include <memory>
#include <vector>

class PlayerLog;
class QOpenGLContext;
class QQmlEngine;
class QQuickItem;
class QQuickRenderControl;
class QQuickWindow;
class QScreen;
class SliceInput;
class SliceItem;

// Span mode: one page shown across several outputs. The page (WallpaperView.qml) lives in an offscreen
// QQuickWindow driven by a QQuickRenderControl, laid out at SpanLayout::pageSize() and rendered at
// SpanLayout::renderScale() into one OpenGL texture. Every output gets a layer-shell window whose SliceItem shows
// its part of that texture.
//
// Everything shares one QRhi (the render control's) on the GUI thread: main() selects the basic render loop and
// OpenGL for span mode, and the slice windows adopt the render control's QRhi, so they sample the texture in the
// same GL context it is rendered in. The texture is a native GL texture rather than a QRhiTexture, as the QRhi
// headers are not part of the public Qt development packages on every distribution (Fedora ships them in
// qt6-qtbase-private-devel).
//
// Pointer input reaches the slice windows; SliceInput forwards it to the page window.
//
// Test aid: with the environment variable LIVELY_WEB_INPUT_TEST set, 3 s after shown() a synthetic Enter at 0,20
// and a mouse move (no button) to 10,20 are sent to the slice window of the last output, and one second later a
// left press and release at 10,20 and a Leave, so a test can check the page coordinates they arrive at without
// touching the user's pointer.
class SpanSurface : public QObject
{
    Q_OBJECT

public:
    explicit SpanSurface(PlayerLog &log, QObject *parent = nullptr);
    ~SpanSurface() override;

    // screens: the QScreen of each output of layout, in the same order. Creates the page (with player and profile
    // as its required properties) and the slice windows, and shows them. Returns false with the reason in error.
    bool start(const SpanLayout &layout, const QList<QScreen *> &screens, QQmlEngine *engine, QObject *player,
               QObject *profile, QString *error);

    const SpanLayout &layout() const { return m_layout; }
    // The offscreen window that hosts the page, and the page itself.
    QQuickWindow *pageWindow() const { return m_pageWindow.get(); }
    QQuickItem *view() const { return m_view.get(); }
    // One window per output, in the order of layout().outputs(); its SliceItem knows the output's name.
    QList<QQuickWindow *> sliceWindows() const;

    // While paused nothing is rendered into the texture, so the slices keep showing the last frame. Resuming
    // renders a frame at once.
    void setRenderingPaused(bool paused);
    // The rendered page as it is now (the last frame while paused), at the texture's size. Null on failure.
    QImage grab(QString *error);

signals:
    // Every slice window has shown its first frame.
    void shown();
    // A slice window was hidden or closed by the compositor.
    void closed();
    // A spanned output went away or changed its geometry, or an output was added: the layout no longer fits.
    void outputsChanged();

private:
    struct Slice
    {
        std::unique_ptr<QQuickWindow> window;
        SliceItem *item = nullptr;  // owned by the window's content item
        QPointer<QScreen> screen;
        bool shown = false;
    };

    bool createTexture(QString *error);
    bool createSlice(qsizetype index, QScreen *screen, QString *error);
    void sliceFrameSwapped(qsizetype index);
    bool makeCurrent();
    void scheduleFrame();
    void renderFrame();
    void sendTestInput();

    PlayerLog &m_log;
    SpanLayout m_layout;
    // Destroyed by ~SpanSurface in a fixed order: page, slices, texture, render control.
    std::unique_ptr<QQuickRenderControl> m_renderControl;
    std::unique_ptr<QQuickWindow> m_pageWindow;
    std::unique_ptr<QQuickItem> m_view;
    std::vector<Slice> m_slices;
    SliceInput *m_input = nullptr;  // a child of this
    QOpenGLContext *m_context = nullptr;  // the render control's QRhi's
    QOffscreenSurface m_surface;          // to make m_context current outside a frame
    uint m_texture = 0;
    QTimer m_frameTimer;
    QElapsedTimer m_sinceFrame;
    int m_minFrameIntervalMs = 0;
    bool m_paused = false;
    bool m_shown = false;
};
