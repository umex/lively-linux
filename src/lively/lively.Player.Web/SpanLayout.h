#pragma once

#include <QList>
#include <QPointF>
#include <QRect>
#include <QRectF>
#include <QSize>
#include <QString>

// One output of a span wallpaper. geometry is QScreen::geometry(): logical pixels in the compositor's global
// coordinate space, so outputs can start at negative coordinates and sit at different heights.
struct SpanOutput
{
    QString name;
    QRect geometry;
    qreal devicePixelRatio = 1.0;
};

// The maths of span mode (--wallpaper-span): one page laid out at the size of the bounding box of all outputs,
// with a window per output that shows the part of the page under that output.
//
// The page is rendered once, at the largest device pixel ratio of the outputs, so no output shows an upscaled
// (blurry) image; outputs with a smaller ratio get a downscaled slice. That makes three coordinate spaces:
// - global: logical pixels of the compositor, as in SpanOutput::geometry;
// - page: logical (CSS) pixels of the page, global minus the top left corner of the bounding box;
// - texture: device pixels of the rendered page, page times renderScale().
class SpanLayout
{
public:
    // Outputs in the order given. An empty list, or outputs that cover no area, give an invalid layout.
    static SpanLayout fromOutputs(const QList<SpanOutput> &outputs);

    bool isValid() const;
    const QList<SpanOutput> &outputs() const { return m_outputs; }

    // The bounding box of all outputs, in global logical pixels. Gaps between outputs (a lower output next to
    // a taller one) are part of the page but no output shows them.
    QRect unionRect() const { return m_union; }
    // The logical size the page is laid out at: unionRect().size().
    QSize pageSize() const { return m_union.size(); }
    // The largest device pixel ratio of the outputs, at least 1.
    qreal renderScale() const { return m_scale; }
    // The size of the rendered page in device pixels: pageSize() * renderScale(), rounded up.
    QSize textureSize() const;

    // The index of the output called name in outputs(), or -1.
    qsizetype indexOf(const QString &name) const;
    // The slice of the rendered page that an output shows, in texture pixels. Not rounded, as fractional ratios
    // give fractional edges. Empty for an unknown name.
    QRectF sourceRect(const QString &name) const;
    // A point in an output's window (logical pixels, relative to the window) as a point on the page (logical
    // pixels, relative to the page). An unknown name returns the point unchanged, as if the output were at the
    // top left corner of the page.
    QPointF toPage(const QString &name, QPointF local) const;

private:
    QList<SpanOutput> m_outputs;
    QRect m_union;
    qreal m_scale = 1.0;
};
