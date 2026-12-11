#include "SliceInput.h"

#include "PlayerLog.h"

#include <QCoreApplication>
#include <QEnterEvent>
#include <QMouseEvent>
#include <QQuickWindow>
#include <QWheelEvent>

using namespace Qt::StringLiterals;

SliceInput::SliceInput(PlayerLog &log, const SpanLayout &layout, QQuickWindow *page, QObject *parent)
    : QObject(parent), m_log(log), m_layout(layout), m_page(page)
{
}

void SliceInput::watch(QQuickWindow *window, const QString &outputName)
{
    m_outputs.insert(window, outputName);
    window->installEventFilter(this);
}

void SliceInput::unwatch(QQuickWindow *window)
{
    window->removeEventFilter(this);
    m_outputs.remove(window);
    if (m_current == window)
        m_current = nullptr;
}

bool SliceInput::eventFilter(QObject *watched, QEvent *event)
{
    switch (event->type()) {
    case QEvent::MouseButtonPress:
    case QEvent::MouseButtonRelease:
    case QEvent::MouseButtonDblClick:
    case QEvent::MouseMove:
    case QEvent::Enter:
    case QEvent::Leave:
    case QEvent::Wheel:
        break;
    default:
        return false;
    }
    const auto output = m_outputs.constFind(watched);
    if (output == m_outputs.cend() || !m_page)
        return false;
    const QString &name = *output;

    switch (event->type()) {
    case QEvent::Enter: {
        m_current = watched;
        const auto *enter = static_cast<QEnterEvent *>(event);
        const QPointF page = m_layout.toPage(name, enter->position());
        QEnterEvent mapped(page, page, page, enter->pointingDevice());
        mapped.setTimestamp(enter->timestamp());
        forward(EnterLeave, name, &mapped);
        return true;
    }
    case QEvent::Leave: {
        // Swallowed either way: the slice itself has nothing to leave.
        if (m_current != watched)
            return true;
        m_current = nullptr;
        QEvent mapped(QEvent::Leave);
        forward(EnterLeave, name, &mapped);
        return true;
    }
    case QEvent::Wheel: {
        const auto *wheel = static_cast<QWheelEvent *>(event);
        const QPointF page = m_layout.toPage(name, wheel->position());
        QWheelEvent mapped(page, page, wheel->pixelDelta(), wheel->angleDelta(), wheel->buttons(), wheel->modifiers(),
                           wheel->phase(), wheel->inverted(), wheel->source(), wheel->pointingDevice());
        mapped.setTimestamp(wheel->timestamp());
        forward(Wheel, name, &mapped);
        return true;
    }
    default: {
        // The pointer can move onto a slice without an Enter first (a drag ending there, a window shown under
        // it); its moves make it the current slice all the same.
        const auto *mouse = static_cast<QMouseEvent *>(event);
        if (mouse->type() == QEvent::MouseMove && mouse->buttons() == Qt::NoButton)
            m_current = watched;
        const QPointF page = m_layout.toPage(name, mouse->position());
        QMouseEvent mapped(mouse->type(), page, page, page, mouse->button(), mouse->buttons(), mouse->modifiers(),
                           mouse->source(), mouse->pointingDevice());
        mapped.setTimestamp(mouse->timestamp());
        forward(Mouse, name, &mapped);
        return true;
    }
    }
}

void SliceInput::forward(Kind kind, const QString &outputName, QEvent *mapped)
{
    if (!m_logged[kind]) {
        m_logged[kind] = true;
        static const QString names[KindCount] = {u"mouse"_s, u"enter and leave"_s, u"wheel"_s};
        m_log.write(u"input: forwarding %1 events from %2"_s.arg(names[kind], outputName));
    }
    QCoreApplication::sendEvent(m_page, mapped);
}
