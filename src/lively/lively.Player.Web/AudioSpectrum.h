#pragma once

#include <array>
#include <complex>
#include <cstddef>
#include <span>
#include <vector>

// The 128 numbers a page's livelyAudioListener(array) gets, from captured audio. Upstream Lively hands the page
// linear FFT bins ("typically 0..1"), so this does the same: the first 1024 frames of a block are mixed to mono,
// Hann-windowed and transformed, and bins 1..128 become the array (index 0 is bin 1). At 48 kHz a bin is
// 46.875 Hz wide, so the array covers about 47 Hz to 6 kHz. A bin's magnitude is m = 2|X| / sum(window), which
// puts a full-scale sine exactly on a bin at 1.0 in that bin, and quieter audio scales linearly below it. The
// page then gets v = min(1, (gain * m)^exponent), so quiet passages still move the bars, and a falling value
// eases down (s = s * decay + v * (1 - decay)) while a rising one jumps up at once, so bars do not flicker.

// The shaping constants: these are what to tune against upstream visualizers.
struct AudioTuning
{
    float gain = 2.0f;
    float exponent = 0.5f;
    float decay = 0.7f;
};

// An in-place radix-2 FFT (forward, no scaling): X_k = sum_n x_n e^(-2 pi i k n / N). The size must be a power
// of two; other sizes leave data unchanged.
void fft(std::span<std::complex<float>> data);

class AudioSpectrum
{
public:
    static constexpr std::size_t FftSize = 1024;
    static constexpr std::size_t Bands = 128;
    using Frame = std::array<float, Bands>;

    explicit AudioSpectrum(AudioTuning tuning = {});

    // The raw magnitudes of bins 1..128 of one FftSize-sample mono block, window applied: no shaping and no
    // state. Missing samples (a shorter span) count as silence and extra ones are ignored; non-finite samples
    // count as 0.
    Frame magnitudes(std::span<const float> mono) const;

    // The next frame for the page: mixes FftSize frames of interleaved audio to mono, takes the magnitudes and
    // shapes them against the previous frame. Mono is the one channel, or (L + R) / 2 of the first two
    // channels when there are more, as wallpapers react to the front pair. Missing frames count as silence,
    // and so does everything when channels < 1.
    Frame analyze(std::span<const float> interleaved, int channels);

    // One band of analyze: v = min(1, (gain * magnitude)^exponent), then v when it is at least previous and
    // previous * decay + v * (1 - decay) when it is lower. A negative or non-finite magnitude counts as 0, a
    // non-finite previous as 0.
    static float shape(float magnitude, float previous, const AudioTuning &tuning);

    // Forgets the previous frame, so the next analyze starts from zeros (after a pause, say).
    void reset();

    const AudioTuning &tuning() const;

private:
    Frame bins(std::vector<std::complex<float>> &block) const;

    AudioTuning m_tuning;
    std::vector<float> m_window;
    std::vector<std::complex<float>> m_twiddles;
    float m_windowSum = 0.0f;
    Frame m_previous{};
};
