#include "AudioCapture.h"

#include <pipewire/pipewire.h>
#include <spa/param/audio/format-utils.h>

#include <QMetaObject>

#include <algorithm>
#include <atomic>
#include <cerrno>
#include <chrono>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <optional>
#include <utility>
#include <vector>

using namespace Qt::StringLiterals;

namespace {

// What is asked for; PipeWire converts whatever the sink runs at, and param_changed tells what was granted.
constexpr std::uint32_t RequestedRate = 48000;
constexpr std::uint32_t RequestedChannels = 2;

// 20 frames a second, as upstream's ~50 ms loopback buffers: one analysis per rate / FramesPerSecond new frames.
constexpr std::uint32_t FramesPerSecond = 20;

// A passive node does not keep the sink (and the graph) running on its own: when nothing plays, the sink can
// suspend and the stream simply gets no data. Drop this if WirePlumber refuses to link a passive capture
// stream on some setup.
constexpr const char *NodePassive = "true";

// Without a frame for this long the page gets one all-zero frame.
constexpr auto IdleTimeout = std::chrono::milliseconds(250);

void initPipeWire()
{
    static std::once_flag once;
    std::call_once(once, [] { pw_init(nullptr, nullptr); });
}

bool isSilent(const AudioSpectrum::Frame &frame)
{
    return std::all_of(frame.begin(), frame.end(), [](float v) { return v == 0.0f; });
}

}  // namespace

// The PipeWire side. The callbacks run on the thread loop, which holds its lock while it runs them; the main
// thread takes the same lock for pw_stream_set_active. The loop-only state (format, samples, spectrum) is
// touched by the loop thread alone, and what crosses to the main thread goes through the mailbox.
struct AudioCapture::Impl
{
    explicit Impl(AudioCapture *owner)
        : owner(owner)
    {
        // Assigned rather than designated: GCC warns about the members a designated initializer leaves out.
        events.version = PW_VERSION_STREAM_EVENTS;
        events.state_changed = &Impl::onStateChanged;
        events.param_changed = &Impl::onParamChanged;
        events.process = &Impl::onProcess;
    }

    // The one slot between the threads: the newest frame, the format and a failure, each until deliver()
    // takes it.
    struct Mailbox
    {
        std::optional<AudioSpectrum::Frame> frame;
        std::optional<std::pair<int, int>> format;  // rate, channels
        std::optional<QString> failure;
    };

    static void onStateChanged(void *data, pw_stream_state old, pw_stream_state state, const char *error);
    static void onParamChanged(void *data, std::uint32_t id, const spa_pod *param);
    static void onProcess(void *data);

    void process();
    void publish(Mailbox &&update);

    AudioCapture *const owner;
    pw_stream_events events{};  // pw_stream_new_simple keeps a pointer to it
    pw_thread_loop *loop = nullptr;
    pw_stream *stream = nullptr;

    // Loop thread only.
    AudioSpectrum spectrum;
    std::vector<float> samples;  // interleaved, the newest BlockFrames frames at most
    std::uint32_t rate = 0;
    std::uint32_t channels = 0;
    std::uint32_t sinceAnalysis = 0;  // frames received since the last analysis

    // Set by the main thread when the page has been given silence: the next process() starts the spectrum and
    // the sample buffer from scratch, so old audio does not come back.
    std::atomic<bool> resetRequested{false};
    // A deliver() is queued on the main thread; frames published meanwhile replace the one in the mailbox.
    std::atomic<bool> deliveryQueued{false};

    std::mutex mutex;
    Mailbox mailbox;
};


void AudioCapture::Impl::onStateChanged(void *data, pw_stream_state, pw_stream_state state, const char *error)
{
    if (state != PW_STREAM_STATE_ERROR)
        return;
    auto *self = static_cast<Impl *>(data);
    Mailbox update;
    update.failure = u"PipeWire stream error: %1"_s.arg(error ? QString::fromUtf8(error) : u"unknown"_s);
    self->publish(std::move(update));
}

void AudioCapture::Impl::onParamChanged(void *data, std::uint32_t id, const spa_pod *param)
{
    if (param == nullptr || id != SPA_PARAM_Format)
        return;
    auto *self = static_cast<Impl *>(data);
    std::uint32_t mediaType = 0;
    std::uint32_t mediaSubtype = 0;
    if (spa_format_parse(param, &mediaType, &mediaSubtype) < 0 || mediaType != SPA_MEDIA_TYPE_audio
        || mediaSubtype != SPA_MEDIA_SUBTYPE_raw) {
        return;
    }
    spa_audio_info_raw info{};
    if (spa_format_audio_raw_parse(param, &info) < 0)
        return;

    self->rate = info.rate;
    self->channels = info.channels;
    self->samples.clear();
    self->sinceAnalysis = 0;
    self->spectrum.reset();

    Mailbox update;
    if (info.format != SPA_AUDIO_FORMAT_F32 || info.rate == 0 || info.channels == 0) {
        // Only F32 was offered, so this should not happen; process() ignores the data then.
        self->channels = 0;
        update.failure = u"PipeWire negotiated an unusable format (format %1, %2 Hz, %3 channels)"_s
                             .arg(info.format)
                             .arg(info.rate)
                             .arg(info.channels);
    } else {
        update.format = std::pair(int(info.rate), int(info.channels));
    }
    self->publish(std::move(update));
}

void AudioCapture::Impl::onProcess(void *data)
{
    static_cast<Impl *>(data)->process();
}

void AudioCapture::Impl::process()
{
    pw_buffer *buffer = pw_stream_dequeue_buffer(stream);
    if (buffer == nullptr)
        return;

    if (resetRequested.exchange(false)) {
        spectrum.reset();
        samples.clear();
        sinceAnalysis = 0;
    }

    const spa_buffer *spaBuffer = buffer->buffer;
    const spa_data *d = spaBuffer->n_datas > 0 ? &spaBuffer->datas[0] : nullptr;
    if (d != nullptr && d->data != nullptr && d->chunk != nullptr && channels > 0) {
        const std::uint32_t offset = std::min(d->chunk->offset, d->maxsize);
        const std::uint32_t size = std::min(d->chunk->size, d->maxsize - offset);
        const std::uint32_t frames = size / (channels * sizeof(float));
        const auto *first = reinterpret_cast<const float *>(static_cast<const std::uint8_t *>(d->data) + offset);
        samples.insert(samples.end(), first, first + std::size_t(frames) * channels);

        // Only the newest BlockFrames frames are ever analysed.
        const std::size_t keep = AudioSpectrum::BlockFrames * channels;
        if (samples.size() > keep)
            samples.erase(samples.begin(), samples.end() - std::ptrdiff_t(keep));

        sinceAnalysis += frames;
        const std::uint32_t hop = std::max<std::uint32_t>(1, rate / FramesPerSecond);
        if (sinceAnalysis >= hop && samples.size() == keep) {
            // The remainder carries over, so the rate averages rate / hop whatever the buffer size; capped below
            // hop, so a large buffer cannot cause a run of analyses on the next buffers.
            sinceAnalysis = std::min(sinceAnalysis - hop, hop - 1);
            Mailbox update;
            update.frame = spectrum.analyze(samples, int(channels));
            publish(std::move(update));
        }
    }

    pw_stream_queue_buffer(stream, buffer);
}

void AudioCapture::Impl::publish(Mailbox &&update)
{
    {
        const std::lock_guard lock(mutex);
        if (update.frame)
            mailbox.frame = update.frame;
        if (update.format)
            mailbox.format = update.format;
        if (update.failure && !mailbox.failure)
            mailbox.failure = std::move(update.failure);
    }
    // At most one queued call: no Qt signal crosses the threads, and a busy main thread is not flooded.
    if (!deliveryQueued.exchange(true))
        QMetaObject::invokeMethod(owner, &AudioCapture::deliver, Qt::QueuedConnection);
}

AudioCapture::AudioCapture(QObject *parent)
    : QObject(parent)
{
    m_idleTimer.setSingleShot(true);
    m_idleTimer.setInterval(IdleTimeout);
    connect(&m_idleTimer, &QTimer::timeout, this, &AudioCapture::onIdle);
}

AudioCapture::~AudioCapture()
{
    stop();
}

bool AudioCapture::available()
{
    return true;
}

bool AudioCapture::start()
{
    if (d)
        return true;

    m_error.clear();
    m_startedEmitted = false;
    m_failedEmitted = false;
    initPipeWire();

    d = std::make_unique<Impl>(this);
    d->loop = pw_thread_loop_new("lively-audio", nullptr);
    if (d->loop == nullptr) {
        stop();
        fail(u"cannot create the PipeWire thread loop"_s);
        return false;
    }

    pw_properties *props = pw_properties_new(
        PW_KEY_MEDIA_TYPE, "Audio",
        PW_KEY_MEDIA_CATEGORY, "Capture",
        PW_KEY_MEDIA_ROLE, "Music",
        PW_KEY_STREAM_CAPTURE_SINK, "true",
        PW_KEY_NODE_NAME, "lively-player-web-capture",
        PW_KEY_APP_NAME, "lively-player-web",
        PW_KEY_NODE_LATENCY, "1024/48000",
        PW_KEY_NODE_PASSIVE, NodePassive,
        nullptr);

    // The stream is created on the loop before it runs; pw_stream_new_simple owns its context.
    d->stream = pw_stream_new_simple(pw_thread_loop_get_loop(d->loop), "lively-player-web-capture", props,
                                     &d->events, d.get());
    if (d->stream == nullptr) {
        const QString reason =
            u"cannot create the PipeWire stream: %1"_s.arg(QString::fromLocal8Bit(std::strerror(errno)));
        stop();
        fail(reason);
        return false;
    }

    std::uint8_t podBuffer[1024];
    spa_pod_builder builder{};
    spa_pod_builder_init(&builder, podBuffer, sizeof podBuffer);
    spa_audio_info_raw info{};
    info.format = SPA_AUDIO_FORMAT_F32;
    info.rate = RequestedRate;
    info.channels = RequestedChannels;
    const spa_pod *params[] = {spa_format_audio_raw_build(&builder, SPA_PARAM_EnumFormat, &info)};

    // Connecting reaches the PipeWire daemon, so this is where a missing server shows. A corked capture starts
    // inactive, so it never runs before the first setActive(true).
    auto flags = pw_stream_flags(PW_STREAM_FLAG_AUTOCONNECT | PW_STREAM_FLAG_MAP_BUFFERS);
    if (!m_active)
        flags = pw_stream_flags(flags | PW_STREAM_FLAG_INACTIVE);
    const int result = pw_stream_connect(d->stream, PW_DIRECTION_INPUT, PW_ID_ANY, flags, params, 1);
    if (result < 0) {
        const QString reason =
            u"cannot connect to PipeWire: %1"_s.arg(QString::fromLocal8Bit(std::strerror(-result)));
        stop();
        fail(reason);
        return false;
    }

    if (pw_thread_loop_start(d->loop) < 0) {
        stop();
        fail(u"cannot start the PipeWire thread loop"_s);
        return false;
    }
    return true;
}

void AudioCapture::stop()
{
    m_idleTimer.stop();
    if (!d)
        return;
    // Stopping joins the loop thread (a no-op when it never ran), so nothing runs the callbacks afterwards.
    if (d->loop != nullptr)
        pw_thread_loop_stop(d->loop);
    if (d->stream != nullptr)
        pw_stream_destroy(d->stream);
    if (d->loop != nullptr)
        pw_thread_loop_destroy(d->loop);
    // A deliver() still queued finds d gone and does nothing.
    d.reset();
}

void AudioCapture::setActive(bool active)
{
    if (active == m_active)
        return;
    m_active = active;
    if (d && d->stream != nullptr) {
        pw_thread_loop_lock(d->loop);
        pw_stream_set_active(d->stream, active);
        pw_thread_loop_unlock(d->loop);
    }
    if (!active) {
        m_idleTimer.stop();
        if (d)
            d->resetRequested = true;
        if (!m_lastFrameSilent)
            emitFrame({});
    }
}

void AudioCapture::deliver()
{
    if (!d)
        return;
    // Cleared before taking the mailbox: a frame published after this queues a new call instead of being lost.
    d->deliveryQueued = false;
    Impl::Mailbox taken;
    {
        const std::lock_guard lock(d->mutex);
        taken = std::exchange(d->mailbox, {});
    }

    // A slot may stop the capture, which ends the delivery.
    if (taken.format && !m_startedEmitted) {
        m_startedEmitted = true;
        emit started(taken.format->first, taken.format->second);
        if (!d)
            return;
    }
    if (taken.failure) {
        fail(*taken.failure);
        if (!d)
            return;
    }
    // A frame computed just before a cork would bring the bars back after the zero frame.
    if (taken.frame && m_active) {
        emitFrame(*taken.frame);
        if (d)
            m_idleTimer.start();
    }
}

void AudioCapture::onIdle()
{
    if (d)
        d->resetRequested = true;
    if (!m_lastFrameSilent)
        emitFrame({});
}

void AudioCapture::emitFrame(const AudioSpectrum::Frame &frame)
{
    m_lastFrameSilent = isSilent(frame);
    emit this->frame(frame);
}

void AudioCapture::fail(const QString &reason)
{
    m_error = reason;
    if (m_failedEmitted)
        return;
    m_failedEmitted = true;
    emit failed(reason);
}
