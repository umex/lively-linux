#include "SpanSurface.h"

#include "LayerSurface.h"
#include "PlayerLog.h"
#include "SliceInput.h"
#include "SliceItem.h"

#include <QCoreApplication>
#include <QEnterEvent>
#include <QGuiApplication>
#include <QMouseEvent>
#include <QOpenGLContext>
#include <QOpenGLFunctions>
#include <QQmlComponent>
#include <QQmlEngine>
#include <QQuickGraphicsDevice>
#include <QQuickItem>
#include <QQuickRenderControl>
#include <QQuickRenderTarget>
#include <QQuickWindow>
#include <QSGRendererInterface>
#include <QScreen>

#include <algorithm>
#include <cmath>

using namespace Qt::StringLiterals;

#ifndef GL_RGBA8
#define GL_RGBA8 0x8058
#endif

namespace {

// Refresh rate assumed for an output that reports none.
constexpr qreal FallbackRefreshRate = 60.0;

QString graphicsApiName(QSGRendererInterface::GraphicsApi api)
{
    switch (api) {
    case QSGRendererInterface::OpenGL:
        return u"OpenGL"_s;
    case QSGRendererInterface::Vulkan:
        return u"Vulkan"_s;
    case QSGRendererInterface::Software:
        return u"software"_s;
    default:
        return u"graphics API %1"_s.arg(int(api));
    }
}

}  // namespace

SpanSurface::SpanSurface(PlayerLog &log, QObject *parent) : QObject(parent), m_log(log)
{
    m_frameTimer.setSingleShot(true);
    connect(&m_frameTimer, &QTimer::timeout, this, &SpanSurface::renderFrame);
}

SpanSurface::~SpanSurface()
{
    // Deleting the page changes the scene; nothing may render any more.
    m_paused = true;
    m_frameTimer.stop();
    // Hiding a window as it is destroyed is not the compositor closing it, and the pointer leaving it is nothing
    // the page needs to see.
    for (Slice &slice : m_slices) {
        if (!slice.window)
            continue;
        disconnect(slice.window.get(), nullptr, this, nullptr);
        if (m_input)
            m_input->unwatch(slice.window.get());
    }
    // The page goes first, as in QQuickWidget, while the render control can still clean up its nodes. It must
    // also go before the slice windows: the GL context is shared, so the page's textures may have been made in
    // it while a slice window's surface was current, and QtWebEngine makes that surface current again to free
    // them. Then the slice windows, which use the render control's QRhi and sample the texture.
    m_view.reset();
    // The page's own objects go with deferred deletes, and free their textures the same way.
    QCoreApplication::sendPostedEvents(nullptr, QEvent::DeferredDelete);
    m_slices.clear();
    if (m_texture && makeCurrent()) {
        m_context->functions()->glDeleteTextures(1, &m_texture);
        m_context->doneCurrent();
    }
    if (m_renderControl)
        m_renderControl->invalidate();
    m_pageWindow.reset();
    m_renderControl.reset();
}

bool SpanSurface::start(const SpanLayout &layout, const QList<QScreen *> &screens, QQmlEngine *engine,
                        QObject *player, QObject *profile, QString *error)
{
    m_layout = layout;
    const QSize pageSize = layout.pageSize();
    const QSize textureSize = layout.textureSize();

    m_renderControl = std::make_unique<QQuickRenderControl>();
    m_pageWindow = std::make_unique<QQuickWindow>(m_renderControl.get());
    m_pageWindow->setColor(Qt::black);
    m_pageWindow->setGeometry(QRect(QPoint(0, 0), pageSize));

    QQmlComponent component(engine);
    component.loadFromModule("LivelyPlayerWeb", "WallpaperView");
    QObject *root = component.createWithInitialProperties({
        {u"player"_s, QVariant::fromValue(player)},
        {u"profile"_s, QVariant::fromValue(profile)},
        {u"useStill"_s, false},
    });
    m_view.reset(qobject_cast<QQuickItem *>(root));
    if (!m_view) {
        delete root;
        *error = u"cannot create the wallpaper view: "_s + component.errorString().trimmed();
        return false;
    }
    m_view->setParentItem(m_pageWindow->contentItem());
    m_view->setSize(pageSize);

    // Creates the QRhi, and with it the GL context, that everything else uses.
    if (!m_renderControl->initialize()) {
        *error = u"cannot initialize the offscreen renderer of span mode"_s;
        return false;
    }
    QSGRendererInterface *renderer = m_pageWindow->rendererInterface();
    const QString loop = qEnvironmentVariableIsEmpty("QSG_RENDER_LOOP")
        ? u"default"_s : qEnvironmentVariable("QSG_RENDER_LOOP");
    m_log.write(u"render loop %1, %2"_s.arg(loop, graphicsApiName(renderer->graphicsApi())));
    if (renderer->graphicsApi() != QSGRendererInterface::OpenGL) {
        *error = u"span mode needs the OpenGL scene graph backend, not %1"_s.arg(
            graphicsApiName(renderer->graphicsApi()));
        return false;
    }
    m_context = static_cast<QOpenGLContext *>(
        renderer->getResource(m_pageWindow.get(), QSGRendererInterface::OpenGLContextResource));
    if (!m_context) {
        *error = u"span mode: the offscreen renderer has no OpenGL context"_s;
        return false;
    }
    m_surface.setFormat(m_context->format());
    m_surface.create();
    if (!createTexture(error))
        return false;

    QQuickRenderTarget target = QQuickRenderTarget::fromOpenGLTexture(m_texture, GL_RGBA8, textureSize);
    target.setDevicePixelRatio(layout.renderScale());
    // GL framebuffers are y-up, so the page would land upside down in the texture; mirrored, its top row is the
    // texture's first row, which is where Qt Quick (and a readback) expects the top of an image.
    target.setMirrorVertically(true);
    m_pageWindow->setRenderTarget(target);

    connect(m_renderControl.get(), &QQuickRenderControl::sceneChanged, this, &SpanSurface::scheduleFrame);
    connect(m_renderControl.get(), &QQuickRenderControl::renderRequested, this, &SpanSurface::scheduleFrame);

    // Not more frames than the fastest output can show.
    qreal refreshRate = 0;
    for (const QScreen *screen : screens)
        refreshRate = std::max(refreshRate, screen->refreshRate());
    if (refreshRate < 1)
        refreshRate = FallbackRefreshRate;
    m_minFrameIntervalMs = int(std::floor(1000.0 / refreshRate));

    // The texture starts undefined; one frame before the page has anything paints it black.
    renderFrame();

    m_input = new SliceInput(m_log, layout, m_pageWindow.get(), this);
    for (qsizetype i = 0; i < screens.size(); ++i) {
        if (!createSlice(i, screens[i], error))
            return false;
    }
    if (qEnvironmentVariableIsSet("LIVELY_WEB_INPUT_TEST"))
        connect(this, &SpanSurface::shown, this, &SpanSurface::sendTestInput);

    connect(qGuiApp, &QGuiApplication::screenAdded, this, [this](QScreen *screen) {
        m_log.write(u"output %1 added"_s.arg(screen->name()));
        emit outputsChanged();
    });
    connect(qGuiApp, &QGuiApplication::screenRemoved, this, [this](QScreen *screen) {
        const bool spanned = std::any_of(m_slices.begin(), m_slices.end(),
                                         [screen](const Slice &slice) { return slice.screen == screen; });
        if (!spanned)
            return;
        m_log.write(u"output %1 removed"_s.arg(screen->name()));
        emit outputsChanged();
    });
    return true;
}

bool SpanSurface::createTexture(QString *error)
{
    if (!makeCurrent()) {
        *error = u"span mode: cannot make the OpenGL context current"_s;
        return false;
    }
    QOpenGLFunctions *gl = m_context->functions();
    const QSize size = m_layout.textureSize();
    GLint maxSize = 0;
    gl->glGetIntegerv(GL_MAX_TEXTURE_SIZE, &maxSize);
    if (size.width() > maxSize || size.height() > maxSize) {
        m_context->doneCurrent();
        *error = u"span mode: the page needs a %1x%2 texture, the GPU allows at most %3x%3"_s.arg(size.width())
                     .arg(size.height())
                     .arg(maxSize);
        return false;
    }
    gl->glGenTextures(1, &m_texture);
    gl->glBindTexture(GL_TEXTURE_2D, m_texture);
    gl->glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
    gl->glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
    gl->glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
    gl->glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
    gl->glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA8, size.width(), size.height(), 0, GL_RGBA, GL_UNSIGNED_BYTE,
                     nullptr);
    gl->glBindTexture(GL_TEXTURE_2D, 0);
    const GLenum glError = gl->glGetError();
    m_context->doneCurrent();
    if (glError != GL_NO_ERROR) {
        *error = u"span mode: cannot create a %1x%2 texture (GL error 0x%3)"_s.arg(size.width())
                     .arg(size.height())
                     .arg(glError, 0, 16);
        return false;
    }
    return true;
}

bool SpanSurface::createSlice(qsizetype index, QScreen *screen, QString *error)
{
    const SpanOutput &output = m_layout.outputs()[index];
    Slice slice;
    slice.screen = screen;
    slice.window = std::make_unique<QQuickWindow>();
    QQuickWindow *window = slice.window.get();
    // Adopting the render control's QRhi (the basic render loop allows that, as everything runs on this
    // thread) keeps the texture in one GL context.
    window->setGraphicsDevice(QQuickGraphicsDevice::fromRhi(m_renderControl->rhi()));
    window->setColor(Qt::black);
    window->setFlags(Qt::FramelessWindowHint | Qt::WindowDoesNotAcceptFocus);
    window->setScreen(screen);
    window->resize(screen->size());
    configureWallpaperLayer(window, screen);
    m_input->watch(window, output.name);

    slice.item = new SliceItem(output.name, m_layout.sourceRect(output.name), window->contentItem());
    slice.item->setSize(window->size());
    slice.item->setTexture(m_texture, m_layout.textureSize());
    SliceItem *item = slice.item;
    connect(window, &QWindow::widthChanged, item, [item, window] { item->setSize(window->size()); });
    connect(window, &QWindow::heightChanged, item, [item, window] { item->setSize(window->size()); });

    connect(window, &QQuickWindow::sceneGraphInitialized, this, [this, window, name = output.name] {
        const bool shared = window->rhi() && window->rhi() == m_renderControl->rhi();
        m_log.write(u"slice %1: %2"_s.arg(name, shared ? u"shares the page's QRhi"_s
                                                       : u"has its own QRhi, not the page's"_s));
    });
    connect(window, &QQuickWindow::frameSwapped, this, [this, index] { sliceFrameSwapped(index); },
            Qt::QueuedConnection);
    connect(window, &QWindow::visibleChanged, this, [this](bool visible) {
        if (!visible)
            emit closed();
    });
    connect(screen, &QScreen::geometryChanged, this, [this, name = output.name](const QRect &geometry) {
        m_log.write(u"output %1 changed to %2x%3 at %4,%5"_s.arg(name)
                        .arg(geometry.width())
                        .arg(geometry.height())
                        .arg(geometry.x())
                        .arg(geometry.y()));
        emit outputsChanged();
    });

    m_slices.push_back(std::move(slice));
    window->show();
    if (!window->handle()) {
        *error = u"cannot create the window for output %1"_s.arg(output.name);
        return false;
    }
    return true;
}

void SpanSurface::sliceFrameSwapped(qsizetype index)
{
    Slice &slice = m_slices[index];
    if (slice.shown)
        return;
    slice.shown = true;
    m_log.write(u"slice %1 shown, %2x%3"_s.arg(slice.item->outputName())
                    .arg(slice.window->width())
                    .arg(slice.window->height()));
    if (m_shown || !std::all_of(m_slices.begin(), m_slices.end(), [](const Slice &s) { return s.shown; }))
        return;
    m_shown = true;
    emit shown();
}

QList<QQuickWindow *> SpanSurface::sliceWindows() const
{
    QList<QQuickWindow *> windows;
    for (const Slice &slice : m_slices)
        windows << slice.window.get();
    return windows;
}

bool SpanSurface::makeCurrent()
{
    return m_context && m_surface.isValid() && m_context->makeCurrent(&m_surface);
}

void SpanSurface::setRenderingPaused(bool paused)
{
    if (paused == m_paused)
        return;
    m_paused = paused;
    m_log.write(paused ? u"rendering paused"_s : u"rendering resumed"_s);
    if (paused) {
        m_frameTimer.stop();
        return;
    }
    renderFrame();
}

void SpanSurface::scheduleFrame()
{
    if (m_paused || m_frameTimer.isActive())
        return;
    const qint64 since = m_sinceFrame.isValid() ? m_sinceFrame.elapsed() : m_minFrameIntervalMs;
    m_frameTimer.start(int(std::max<qint64>(0, m_minFrameIntervalMs - since)));
}

void SpanSurface::renderFrame()
{
    if (m_paused)
        return;
    m_frameTimer.stop();
    m_renderControl->polishItems();
    m_renderControl->beginFrame();
    m_renderControl->sync();
    m_renderControl->render();
    m_renderControl->endFrame();
    m_sinceFrame.start();
    // The slice windows render on their own, paced by the compositor's frame callbacks.
    for (const Slice &slice : m_slices)
        slice.item->update();
}

void SpanSurface::sendTestInput()
{
    // Test aid (LIVELY_WEB_INPUT_TEST), see the class comment. Sent to the slice window, as the compositor's
    // events are, so SliceInput forwards them like real ones.
    QQuickWindow *window = m_slices.back().window.get();
    const QPointF point(10, 20);
    m_log.write(u"input test: synthetic mouse events at 10,20 on %1"_s.arg(m_slices.back().item->outputName()));
    QTimer::singleShot(3000, this, [window, point] {
        // As from the compositor, the pointer enters (at the left edge) before it moves: QtWebEngine makes a
        // mousemove only of a hover move to a new position, not of the hover enter that comes first.
        const QPointF edge(0, point.y());
        QEnterEvent enter(edge, edge, window->mapToGlobal(edge));
        QCoreApplication::sendEvent(window, &enter);
        QMouseEvent move(QEvent::MouseMove, point, point, window->mapToGlobal(point), Qt::NoButton, Qt::NoButton,
                         Qt::NoModifier);
        QCoreApplication::sendEvent(window, &move);
    });
    QTimer::singleShot(4000, this, [window, point] {
        QMouseEvent press(QEvent::MouseButtonPress, point, point, window->mapToGlobal(point), Qt::LeftButton,
                          Qt::LeftButton, Qt::NoModifier);
        QCoreApplication::sendEvent(window, &press);
        QMouseEvent release(QEvent::MouseButtonRelease, point, point, window->mapToGlobal(point), Qt::LeftButton,
                            Qt::NoButton, Qt::NoModifier);
        QCoreApplication::sendEvent(window, &release);
        QEvent leave(QEvent::Leave);
        QCoreApplication::sendEvent(window, &leave);
    });
}

QImage SpanSurface::grab(QString *error)
{
    if (!makeCurrent()) {
        *error = u"cannot make the OpenGL context current"_s;
        return {};
    }
    QOpenGLFunctions *gl = m_context->functions();
    const QSize size = m_layout.textureSize();
    QImage image(size, QImage::Format_RGBA8888);
    GLuint framebuffer = 0;
    gl->glGenFramebuffers(1, &framebuffer);
    gl->glBindFramebuffer(GL_FRAMEBUFFER, framebuffer);
    gl->glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, m_texture, 0);
    const GLenum status = gl->glCheckFramebufferStatus(GL_FRAMEBUFFER);
    if (status == GL_FRAMEBUFFER_COMPLETE) {
        gl->glPixelStorei(GL_PACK_ALIGNMENT, 4);
        // The texture holds the page top row first (see setMirrorVertically), as QImage does.
        gl->glReadPixels(0, 0, size.width(), size.height(), GL_RGBA, GL_UNSIGNED_BYTE, image.bits());
    }
    gl->glBindFramebuffer(GL_FRAMEBUFFER, m_context->defaultFramebufferObject());
    gl->glDeleteFramebuffers(1, &framebuffer);
    const GLenum glError = gl->glGetError();
    m_context->doneCurrent();
    if (status != GL_FRAMEBUFFER_COMPLETE) {
        *error = u"cannot read the page texture (framebuffer status 0x%1)"_s.arg(status, 0, 16);
        return {};
    }
    if (glError != GL_NO_ERROR) {
        *error = u"cannot read the page texture (GL error 0x%1)"_s.arg(glError, 0, 16);
        return {};
    }
    // The page is opaque; an RGB image keeps the JPEG writer from dropping an alpha channel it would have to
    // ignore anyway.
    return image.convertToFormat(QImage::Format_RGB32);
}
