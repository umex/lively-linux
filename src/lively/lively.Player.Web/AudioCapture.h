#pragma once

#include "AudioSpectrum.h"

#include <QObject>
#include <QString>
#include <QTimer>

#include <memory>

// Captures what the default output plays (the monitor of the default sink) through PipeWire and turns it into the
// 128 numbers of livelyAudioListener, about 60 times a second while there is sound. PipeWire runs the stream on
// its own thread loop; frames reach the main thread through a one-slot mailbox, so a slow main thread only ever
// sees the newest frame. Without PipeWire at build time (LIVELY_WEB_AUDIO off or not found) the same class is
// a stub whose start() fails.
class AudioCapture : public QObject
{
    Q_OBJECT

public:
    explicit AudioCapture(QObject *parent = nullptr);
    ~AudioCapture() override;

    // True when the player was built with PipeWire (LIVELY_WEB_AUDIO).
    static bool available();

    // Connects to PipeWire and starts the capture stream on the thread loop. Returns false, after setting
    // error() and emitting failed, when PipeWire cannot be reached. Does nothing and returns true when already
    // started.
    bool start();
    // Disconnects; safe to call twice and after a failed start. Emits nothing.
    void stop();

    // Uncorks (true) or corks (false) the stream; while corked PipeWire produces no frames. Works before start(),
    // which then connects in that state. Corking emits one all-zero frame when the last frame was not silent, so
    // a page does not keep its last bars.
    void setActive(bool active);
    bool isActive() const { return m_active; }

    // The last failure, empty when none.
    QString error() const { return m_error; }

signals:
    // The real format, once per start(), when PipeWire has negotiated it.
    void started(int rate, int channels);
    // The shaped numbers for the page, at most about 60 per second. After 250 ms without one (the sink went
    // quiet or stopped delivering) one all-zero frame follows, so a visualizer settles.
    void frame(const AudioSpectrum::Frame &frame);
    // A connection or stream failure, once per start().
    void failed(const QString &reason);

private:
    struct Impl;

    void deliver();
    void onIdle();
    void emitFrame(const AudioSpectrum::Frame &frame);
    void fail(const QString &reason);

    std::unique_ptr<Impl> d;
    QTimer m_idleTimer;
    QString m_error;
    bool m_active = true;
    bool m_lastFrameSilent = true;
    bool m_startedEmitted = false;
    bool m_failedEmitted = false;
};
