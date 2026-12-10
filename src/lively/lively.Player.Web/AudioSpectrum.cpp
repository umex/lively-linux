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

AudioSpectrum::AudioSpectrum()
    : m_twiddles(twiddles(FftSize))
{
}

AudioSpectrum::Frame AudioSpectrum::magnitudes(std::span<const float> interleaved, int channels) const
{
    std::vector<std::complex<float>> block(FftSize);
    if (channels >= 1) {
        const auto stride = static_cast<std::size_t>(channels);
        const std::size_t available = interleaved.size() / stride;
        const std::size_t count = std::min(available, BlockFrames);
        // The newest frames: the last count whole frames of the span.
        const std::size_t first = available - count;
        for (std::size_t i = 0; i < count; ++i) {
            const std::size_t at = (first + i) * stride;
            const float left = finiteOrZero(interleaved[at]);
            block[2 * i] = left;
            block[2 * i + 1] = channels == 1 ? left : finiteOrZero(interleaved[at + 1]);
        }
    }
    transform(block, m_twiddles);

    // 1 / sqrt(FftSize) as upstream's MathNet scaling, times sqrt(UpstreamLength / FftSize) so a tone reaches
    // the value of upstream's longer transform.
    const float scale = static_cast<float>(std::sqrt(static_cast<double>(UpstreamLength))
                                           / static_cast<double>(FftSize));
    Frame frame{};
    for (std::size_t k = 0; k < Bands; ++k)
        frame[k] = std::abs(block[k]) * scale;
    return frame;
}

AudioSpectrum::Frame AudioSpectrum::analyze(std::span<const float> interleaved, int channels)
{
    const Frame current = magnitudes(interleaved, channels);

    // Upstream's vertical smoothing: the mean magnitude of the last two frames.
    Frame vertical = current;
    if (m_hasPrevious) {
        for (std::size_t k = 0; k < Bands; ++k)
            vertical[k] = (current[k] + m_previous[k]) * 0.5f;
    }
    m_previous = current;
    m_hasPrevious = true;

    // Upstream's horizontal smoothing: the sum over h in [max(i - 1, 0), min(i + 1, 128)) divided by
    // (1 + 1) * 2, so a bin and the one below it, over 4.
    Frame out{};
    for (std::size_t i = 0; i < Bands; ++i)
        out[i] = ((i > 0 ? vertical[i - 1] : 0.0f) + vertical[i]) / 4.0f;
    return out;
}

void AudioSpectrum::reset()
{
    m_previous.fill(0.0f);
    m_hasPrevious = false;
}
