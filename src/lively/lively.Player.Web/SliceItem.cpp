#include "SliceItem.h"

#include <QQuickWindow>
#include <QSGImageNode>
#include <QSGTexture>
#include <qsgtexture_platform.h>

SliceItem::SliceItem(const QString &name, const QRectF &sourceRect, QQuickItem *parent)
    : QQuickItem(parent), m_name(name), m_sourceRect(sourceRect)
{
    setFlag(ItemHasContents);
}

void SliceItem::setTexture(uint textureId, const QSize &size)
{
    m_textureId = textureId;
    m_textureSize = size;
    ++m_generation;
    update();
}

QSGNode *SliceItem::updatePaintNode(QSGNode *oldNode, UpdatePaintNodeData *)
{
    auto *node = static_cast<QSGImageNode *>(oldNode);
    if (m_textureId == 0 || m_textureSize.isEmpty() || width() <= 0 || height() <= 0) {
        delete node;
        return nullptr;
    }
    // The node's texture wraps the GL texture of one generation. A node the scene graph dropped (its window
    // lost its graphics resources) comes back as null and wraps the texture anew.
    if (!node) {
        node = window()->createImageNode();
        node->setOwnsTexture(true);
        node->setFiltering(QSGTexture::Linear);
        m_nodeGeneration = -1;
    }
    if (m_nodeGeneration != m_generation) {
        // The texture stays SpanSurface's: the wrapper does not take ownership of the GL texture.
        node->setTexture(QNativeInterface::QSGOpenGLTexture::fromNative(m_textureId, window(), m_textureSize,
                                                                         QQuickWindow::TextureIsOpaque));
        m_nodeGeneration = m_generation;
    }
    node->setSourceRect(m_sourceRect);
    node->setRect(boundingRect());
    return node;
}
