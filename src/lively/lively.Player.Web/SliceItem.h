#pragma once

#include <QQuickItem>
#include <QRectF>
#include <QSize>
#include <QString>

// The content of one slice window in span mode: the part of the shared page texture under one output, stretched
// over the whole item. The texture is a native OpenGL texture that SpanSurface renders the page into; the slice
// window samples it through the same QRhi (and so the same GL context).
class SliceItem : public QQuickItem
{
    Q_OBJECT

public:
    // name: the output, as in SpanLayout; sourceRect: its part of the texture, in texture pixels.
    SliceItem(const QString &name, const QRectF &sourceRect, QQuickItem *parent = nullptr);

    const QString &outputName() const { return m_name; }

    // A new (or recreated) texture: the next paint wraps it anew. 0 shows nothing.
    void setTexture(uint textureId, const QSize &size);

protected:
    QSGNode *updatePaintNode(QSGNode *oldNode, UpdatePaintNodeData *data) override;

private:
    const QString m_name;
    const QRectF m_sourceRect;
    uint m_textureId = 0;
    QSize m_textureSize;
    // Bumped by setTexture; the node remembers the generation its QSGTexture wraps.
    int m_generation = 0;
    int m_nodeGeneration = -1;  // of the texture the paint node wraps; only touched in updatePaintNode
};
