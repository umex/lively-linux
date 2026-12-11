#include "SpanLayout.h"

#include <QtMath>

#include <cmath>

SpanLayout SpanLayout::fromOutputs(const QList<SpanOutput> &outputs)
{
    SpanLayout layout;
    layout.m_outputs = outputs;
    for (const SpanOutput &output : outputs) {
        layout.m_union = layout.m_union.united(output.geometry);
        // A ratio below 1 (or a nonsense one) would render the page below its logical size; never go under 1.
        if (std::isfinite(output.devicePixelRatio) && output.devicePixelRatio > layout.m_scale)
            layout.m_scale = output.devicePixelRatio;
    }
    return layout;
}

bool SpanLayout::isValid() const
{
    return !m_outputs.isEmpty() && !m_union.isEmpty();
}

QSize SpanLayout::textureSize() const
{
    return QSize(qCeil(m_union.width() * m_scale), qCeil(m_union.height() * m_scale));
}

qsizetype SpanLayout::indexOf(const QString &name) const
{
    for (qsizetype i = 0; i < m_outputs.size(); ++i) {
        if (m_outputs[i].name == name)
            return i;
    }
    return -1;
}

QRectF SpanLayout::sourceRect(const QString &name) const
{
    const qsizetype index = indexOf(name);
    if (index < 0)
        return {};
    const QRect &geometry = m_outputs[index].geometry;
    const QPointF offset = geometry.topLeft() - m_union.topLeft();
    return QRectF(offset * m_scale, QSizeF(geometry.size()) * m_scale);
}

QPointF SpanLayout::toPage(const QString &name, QPointF local) const
{
    const qsizetype index = indexOf(name);
    if (index < 0)
        return local;
    return local + QPointF(m_outputs[index].geometry.topLeft() - m_union.topLeft());
}
