#include "AudioCapture.h"

using namespace Qt::StringLiterals;

// The build without PipeWire: start() fails, so the player reports that audio data is unavailable and goes on.

struct AudioCapture::Impl
{
};

AudioCapture::AudioCapture(QObject *parent)
    : QObject(parent)
{
}

AudioCapture::~AudioCapture() = default;

bool AudioCapture::available()
{
    return false;
}

bool AudioCapture::start()
{
    m_failedEmitted = false;
    fail(u"built without PipeWire"_s);
    return false;
}

void AudioCapture::stop()
{
}

void AudioCapture::setActive(bool active)
{
    m_active = active;
}

void AudioCapture::fail(const QString &reason)
{
    m_error = reason;
    if (m_failedEmitted)
        return;
    m_failedEmitted = true;
    emit failed(reason);
}
