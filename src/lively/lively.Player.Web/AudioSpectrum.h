#pragma once

#include <array>
#include <complex>
#include <cstddef>
#include <span>
#include <vector>

// The 128 numbers a page's livelyAudioListener(array) gets, from captured audio. This mirrors upstream Lively's
// NAudioVisualizerService, so visualizers tuned on Windows react to the same numbers here:
// - Upstream transforms the first 4800 floats of each ~50 ms WASAPI loopback buffer, interleaved stereo taken as
//   one real sequence (L0 R0 L1 R1 ...), without de-interleaving and without a window. Here the block is the
//   newest BlockFrames frames, interleaved the same way into FftSize = 4096 samples (the power of two nearest
//   4800). As the interleaved series runs at twice the frame rate, a bin is 2 * rate / 4096 wide: 23.4 Hz at
//   48 kHz (upstream's are 20 Hz), so the 128 values cover DC to about 3 kHz.
// - Upstream's MathNet forward transform is scaled by 1 / sqrt(N); a bin's magnitude here is
//   |X_k| * sqrt(UpstreamLength) / FftSize, which is 1 / sqrt(FftSize) times sqrt(UpstreamLength / FftSize), so a
//   tone gives the number upstream's 4800-point transform gives.
// - Vertical smoothing: a bin is the mean of its magnitudes in the last two frames (one frame after a reset).
// - Horizontal smoothing: out[i] = (vs[i - 1] + vs[i]) / 4, and out[0] = vs[0] / 4.
// Index 0 is the DC bin. The values are non-negative and not capped: a full-scale sine centred on a bin gives
// about sqrt(4800) / 8 = 8.7 at that index and the next.

// An in-place radix-2 FFT (forward, no scaling): X_k = sum_n x_n e^(-2 pi i k n / N). The size must be a power
// of two; other sizes leave data unchanged.
void fft(std::span<std::complex<float>> data);

class AudioSpectrum
{
public:
    // The frames of one analysis, and the transform length: their two channels interleaved.
    static constexpr std::size_t BlockFrames = 2048;
    static constexpr std::size_t FftSize = 2 * BlockFrames;
    // Upstream's transform length: the 4800 floats (2400 stereo frames) it takes from each loopback buffer.
    // Magnitudes are scaled to that length, so the numbers match upstream's.
    static constexpr std::size_t UpstreamLength = 4800;
    static constexpr std::size_t Bands = 128;
    using Frame = std::array<float, Bands>;

    AudioSpectrum();

    // The scaled magnitudes |X_k| * sqrt(UpstreamLength) / FftSize of bins 0..127 of one block, without
    // smoothing and without state. The block is the newest BlockFrames frames of interleaved audio, as the
    // sequence L0 R0 L1 R1 ...: a mono capture repeats each sample (L = R), and of more channels only the first
    // two count. Missing frames (a shorter span) count as silence after the given ones, non-finite samples
    // count as 0, and everything is silence when channels < 1.
    Frame magnitudes(std::span<const float> interleaved, int channels) const;

    // The next frame for the page: the magnitudes of the block averaged with those of the previous frame, then
    // out[i] = (vs[i - 1] + vs[i]) / 4 (out[0] = vs[0] / 4).
    Frame analyze(std::span<const float> interleaved, int channels);

    // Forgets the previous frame, so the next analyze is not averaged with it (after a pause, say).
    void reset();

private:
    std::vector<std::complex<float>> m_twiddles;
    Frame m_previous{};
    bool m_hasPrevious = false;
};
