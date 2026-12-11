#pragma once

#include "SpanLayout.h"

#include <QHash>
#include <QObject>
#include <QPointer>
#include <QString>

class PlayerLog;
class QQuickWindow;

// Span mode's pointer input. The compositor sends pointer events to the slice window under the pointer, but the
// page lives in SpanSurface's offscreen window, which no input reaches by itself. An event filter on every slice
// window maps the window-local position to the page (SpanLayout::toPage) and sends the event to the page window
// instead, as QQuickWidget does for its offscreen window:
// - mouse presses, releases, double clicks and moves; a move without buttons is how Qt reports hovering to a
//   window, and Qt Quick turns it into the hover events that give the page its mousemove;
// - Enter and Leave, so the page sees the pointer arrive and go. Leave is only forwarded from the slice the
//   pointer was last on, so a Leave from the previous output that Qt delivers after the Enter on the next one
//   cannot end the hover there;
// - wheel events.
// The page window sits at 0,0 of the page, so page coordinates are its local, scene and global positions alike.
// A drag that started on one output keeps reporting to that slice (Wayland's implicit grab), with positions
// past its edges that map onto the neighbouring outputs' part of the page.
//
// Not forwarded: touch events (touch screens are out of scope; Qt's mouse events synthesized from unhandled
// touches still arrive), and the page's cursor shape, which Qt Quick sets on the offscreen window, where nobody
// sees it. Keyboard input never reaches a slice (keyboard interactivity none).
class SliceInput : public QObject
{
public:
    SliceInput(PlayerLog &log, const SpanLayout &layout, QQuickWindow *page, QObject *parent = nullptr);

    // Forwards the pointer input of window, the slice of the output called outputName, until it is destroyed.
    void watch(QQuickWindow *window, const QString &outputName);
    void unwatch(QQuickWindow *window);

protected:
    bool eventFilter(QObject *watched, QEvent *event) override;

private:
    enum Kind { Mouse, EnterLeave, Wheel, KindCount };

    void forward(Kind kind, const QString &outputName, QEvent *mapped);

    PlayerLog &m_log;
    const SpanLayout m_layout;
    QPointer<QQuickWindow> m_page;
    QHash<const QObject *, QString> m_outputs;
    // The slice the pointer last entered or moved on.
    const QObject *m_current = nullptr;
    bool m_logged[KindCount] = {};
};
