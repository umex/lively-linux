#include "AudioSpectrum.h"

#include <algorithm>
#include <cmath>
#include <numbers>

namespace {

// e^(-2 pi i k / n) for k in [0, n / 2): the twiddles of every stage of an n-point FFT, as a stage of size m
// uses every (n / m)-th one. Computed in double so the float table is accurate to the last bit.
std::vector<std::complex<float>> twiddles(std::size_t n)
{
    std::vector<std::complex<float>> table(n / 2);
    for (std::size_t k = 0; k < table.size(); ++k) {
        const double angle = -2.0 * std::numbers::pi * static_cast<double>(k) / static_cast<double>(n);
        table[k] = {static_cast<float>(std::cos(angle)), static_cast<float>(std::sin(angle))};
    }
    return table;
}

bool isPowerOfTwo(std::size_t n)
{
    return n != 0 && (n & (n - 1)) == 0;
}

// The iterative Cooley-Tukey FFT: bit-reversal permutation, then butterflies of size 2, 4, ..., n. table holds
// the twiddles of an n-point FFT.
void transform(std::span<std::complex<float>> data, std::span<const std::complex<float>> table)
{
    const std::size_t n = data.size();
    for (std::size_t i = 1, j = 0; i < n; ++i) {
        std::size_t bit = n >> 1;
        for (; j & bit; bit >>= 1)
            j ^= bit;
        j ^= bit;
        if (i < j)
            std::swap(data[i], data[j]);
    }
    for (std::size_t size = 2; size <= n; size <<= 1) {
        const std::size_t half = size / 2;
        const std::size_t stride = n / size;
        for (std::size_t start = 0; start < n; start += size) {
            for (std::size_t k = 0; k < half; ++k) {
                const std::complex<float> odd = table[k * stride] * data[start + k + half];
                data[start + k + half] = data[start + k] - odd;
                data[start + k] += odd;
            }
        }
    }
}

float finiteOrZero(float sample)
{
    return std::isfinite(sample) ? sample : 0.0f;
}

}  // namespace

void fft(std::span<std::complex<float>> data)
{
    if (!isPowerOfTwo(data.size()))
        return;
    transform(data, twiddles(data.size()));
}

AudioSpectrum::AudioSpectrum(AudioTuning tuning)
    : m_tuning(tuning)
    , m_window(FftSize)
    , m_twiddles(twiddles(FftSize))
{
    // The periodic Hann window, whose coefficients sum to FftSize / 2; the sum still comes from the table so
    // the normalisation matches the window exactly.
    double sum = 0.0;
    for (std::size_t i = 0; i < FftSize; ++i) {
        const double phase = 2.0 * std::numbers::pi * static_cast<double>(i) / static_cast<double>(FftSize);
        const double w = 0.5 * (1.0 - std::cos(phase));
        m_window[i] = static_cast<float>(w);
        sum += w;
    }
    m_windowSum = static_cast<float>(sum);
}

AudioSpectrum::Frame AudioSpectrum::magnitudes(std::span<const float> mono) const
{
    std::vector<std::complex<float>> block(FftSize);
    const std::size_t count = std::min(mono.size(), FftSize);
    for (std::size_t i = 0; i < count; ++i)
        block[i] = finiteOrZero(mono[i]);
    return bins(block);
}

AudioSpectrum::Frame AudioSpectrum::analyze(std::span<const float> interleaved, int channels)
{
    std::vector<std::complex<float>> block(FftSize);
    if (channels >= 1) {
        const auto stride = static_cast<std::size_t>(channels);
        const std::size_t count = std::min(interleaved.size() / stride, FftSize);
        for (std::size_t i = 0; i < count; ++i) {
            const float left = finiteOrZero(interleaved[i * stride]);
            block[i] = channels == 1 ? left : (left + finiteOrZero(interleaved[i * stride + 1])) * 0.5f;
        }
    }
    const Frame raw = bins(block);
    for (std::size_t k = 0; k < Bands; ++k)
        m_previous[k] = shape(raw[k], m_previous[k], m_tuning);
    return m_previous;
}

float AudioSpectrum::shape(float magnitude, float previous, const AudioTuning &tuning)
{
    if (!std::isfinite(previous))
        previous = 0.0f;
    float v = 0.0f;
    if (std::isfinite(magnitude) && magnitude > 0.0f)
        v = std::min(1.0f, std::pow(tuning.gain * magnitude, tuning.exponent));
    if (v >= previous)
        return v;
    return previous * tuning.decay + v * (1.0f - tuning.decay);
}

void AudioSpectrum::reset()
{
    m_previous.fill(0.0f);
}

const AudioTuning &AudioSpectrum::tuning() const
{
    return m_tuning;
}

// Windows and transforms a mono block of FftSize samples in place, and returns m = 2|X| / sum(window) of bins
// 1..Bands.
AudioSpectrum::Frame AudioSpectrum::bins(std::vector<std::complex<float>> &block) const
{
    for (std::size_t i = 0; i < FftSize; ++i)
        block[i] *= m_window[i];
    transform(block, m_twiddles);
    Frame frame{};
    for (std::size_t k = 0; k < Bands; ++k)
        frame[k] = 2.0f * std::abs(block[k + 1]) / m_windowSum;
    return frame;
}
