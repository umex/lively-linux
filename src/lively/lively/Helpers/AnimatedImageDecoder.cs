using System;
using System.Collections.Generic;
using System.Threading;
using SkiaSharp;

namespace lively.Helpers
{
    /// <summary>A picture could not be played as an animation; the message says why.</summary>
    public sealed class AnimatedImageException(string message, Exception? inner = null) : Exception(message, inner);

    /// <summary>The decoded frames of an animated picture, all of one size, and how to play them.</summary>
    /// <typeparam name="TFrame">What a frame was made into; disposed with the animation when it is disposable.</typeparam>
    public sealed class AnimatedImage<TFrame> : IDisposable
    {
        public AnimatedImage(IReadOnlyList<TFrame> frames, IReadOnlyList<TimeSpan> durations, int repetitionCount, SKSizeI frameSize)
        {
            if (frames.Count == 0 || frames.Count != durations.Count)
            {
                throw new ArgumentException("An animation needs one duration per frame and at least one frame.");
            }
            Frames = frames;
            Durations = durations;
            RepetitionCount = repetitionCount;
            FrameSize = frameSize;
        }

        public IReadOnlyList<TFrame> Frames { get; }

        /// <summary>How long each frame shows, as stored in the file (see <see cref="AnimationTimeline.FrameDuration"/>).</summary>
        public IReadOnlyList<TimeSpan> Durations { get; }

        /// <summary>How often the animation repeats after its first play: -1 for ever, 0 plays it once.</summary>
        public int RepetitionCount { get; }

        /// <summary>Size in pixels of every frame.</summary>
        public SKSizeI FrameSize { get; }

        public void Dispose()
        {
            foreach (var frame in Frames)
            {
                (frame as IDisposable)?.Dispose();
            }
        }
    }

    /// <summary>
    /// Decodes animated GIF and WebP pictures with SkiaSharp's <see cref="SKCodec"/> into complete frames scaled to
    /// the size they are shown at. Frames are composed the way the file asks: a frame is drawn over the one it
    /// depends on (<see cref="SKCodecFrameInfo.RequiredFrame"/>), after that one's disposal.
    /// </summary>
    public static class AnimatedImageDecoder
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        /// <summary>Most bytes the scaled frames of one animation may take; larger ones are scaled down further.</summary>
        public const long DefaultMemoryBudget = 64L * 1024 * 1024;

        /// <summary>
        /// Largest picture (width × height) decoded. Each frame is composed at this size first, in a canvas and at
        /// times a saved copy (16 MiB each at most), besides the budget of the scaled frames.
        /// </summary>
        public const long MaxSourcePixels = 2048L * 2048;

        /// <summary>Frames after this many are left out.</summary>
        public const int MaxFrames = 1000;

        private const int BytesPerPixel = 4;

        /// <summary>
        /// Size of the frames: the picture scaled to cover <paramref name="target"/> (as a picture filling a tile is
        /// shown), never larger than the picture, and smaller still when <paramref name="frameCount"/> frames would
        /// take more than <paramref name="memoryBudget"/> bytes.
        /// </summary>
        public static SKSizeI FrameSize(SKSizeI source, SKSizeI target, int frameCount, long memoryBudget = DefaultMemoryBudget)
        {
            if (source.Width <= 0 || source.Height <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(source), "The picture has no pixels.");
            }
            var scale = 1.0;
            if (target.Width > 0 && target.Height > 0)
            {
                scale = Math.Min(1.0, Math.Max((double)target.Width / source.Width, (double)target.Height / source.Height));
            }
            var bytes = (double)source.Width * source.Height * scale * scale * BytesPerPixel * Math.Max(1, frameCount);
            if (bytes > memoryBudget)
            {
                scale *= Math.Sqrt(memoryBudget / bytes);
            }
            return new SKSizeI(Math.Max(1, (int)Math.Round(source.Width * scale)), Math.Max(1, (int)Math.Round(source.Height * scale)));
        }

        /// <summary>
        /// Decodes the picture at <paramref name="path"/>. Each composed frame, scaled to <see cref="FrameSize"/>, is
        /// passed to <paramref name="createFrame"/>, which must copy what it keeps: the bitmap is reused.
        /// </summary>
        /// <param name="target">Size in pixels the picture is shown at; empty keeps the picture's size.</param>
        /// <exception cref="AnimatedImageException">The file is missing, not a GIF or WebP, too large or broken.</exception>
        /// <exception cref="OperationCanceledException">Cancelled; the frames made so far are disposed.</exception>
        public static AnimatedImage<TFrame> Decode<TFrame>(string path, SKSizeI target, Func<SKBitmap, TFrame> createFrame,
            CancellationToken ct, long memoryBudget = DefaultMemoryBudget)
        {
            ct.ThrowIfCancellationRequested();
            using var codec = SKCodec.Create(path, out var result)
                ?? throw new AnimatedImageException($"{path} is not a picture that can be read ({result}).");
            if (codec.EncodedFormat is not (SKEncodedImageFormat.Gif or SKEncodedImageFormat.Webp))
            {
                throw new AnimatedImageException($"{path} is a {codec.EncodedFormat} picture; only GIF and WebP are played.");
            }
            var source = codec.Info.Size;
            if (source.Width <= 0 || source.Height <= 0 || (long)source.Width * source.Height > MaxSourcePixels)
            {
                throw new AnimatedImageException($"{path} is {source.Width}x{source.Height}; pictures of more than {MaxSourcePixels} pixels are not played.");
            }

            var frameInfos = FrameInfos(codec, path);
            var count = frameInfos.Length;
            var size = FrameSize(source, target, count, memoryBudget);

            var frames = new List<TFrame>(count);
            var durations = new List<TimeSpan>(count);
            var full = new SKImageInfo(source.Width, source.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            SKBitmap? saved = null;
            try
            {
                using var canvas = new SKBitmap(full);
                using var scaled = size == source ? null : new SKBitmap(full.WithSize(size.Width, size.Height));
                // The frame the canvas holds, and the frame kept in saved, composed; -1 when none.
                var canvasFrame = -1;
                var savedFrame = -1;
                for (var i = 0; i < count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var prior = PriorFrame(frameInfos, i, canvasFrame, savedFrame);
                    if (prior == -1)
                    {
                        // Either the frame needs nothing before it, or the codec decodes what it needs itself.
                        canvas.Erase(SKColor.Empty);
                    }
                    else if (prior != canvasFrame)
                    {
                        Copy(saved!, canvas);
                    }

                    var decoded = codec.GetPixels(full, canvas.GetPixels(), canvas.RowBytes, new SKCodecOptions(i, prior));
                    canvasFrame = i;
                    if (decoded is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
                    {
                        if (i == 0)
                        {
                            throw new AnimatedImageException($"The first frame of {path} could not be decoded ({decoded}).");
                        }
                        Logger.Warn($"Frame {i} of {path} could not be decoded ({decoded}); playing the {i} frames before it.");
                        break;
                    }

                    // Keep this frame while the next ones are drawn and then taken away again (restore previous).
                    if (i + 1 < count && frameInfos[i + 1].DisposalMethod == SKCodecAnimationDisposalMethod.RestorePrevious
                        && frameInfos[i].DisposalMethod != SKCodecAnimationDisposalMethod.RestorePrevious)
                    {
                        saved ??= new SKBitmap(full);
                        Copy(canvas, saved);
                        savedFrame = i;
                    }

                    if (scaled != null && !canvas.ScalePixels(scaled, new SKSamplingOptions(SKCubicResampler.Mitchell)))
                    {
                        throw new AnimatedImageException($"Frame {i} of {path} could not be scaled.");
                    }
                    frames.Add(createFrame(scaled ?? canvas));
                    durations.Add(TimeSpan.FromMilliseconds(Math.Max(0, frameInfos[i].Duration)));
                    if (decoded == SKCodecResult.IncompleteInput)
                    {
                        Logger.Warn($"{path} ends within frame {i}; playing the frames up to it.");
                        break;
                    }
                }
                return new AnimatedImage<TFrame>(frames, durations, codec.RepetitionCount, size);
            }
            catch
            {
                foreach (var frame in frames)
                {
                    (frame as IDisposable)?.Dispose();
                }
                throw;
            }
            finally
            {
                saved?.Dispose();
            }
        }

        /// <summary>
        /// The frame information of the first <see cref="MaxFrames"/> frames, read one by one (the codec still reads
        /// the whole file to count them). A picture that is not animated has none; it is one frame.
        /// </summary>
        private static SKCodecFrameInfo[] FrameInfos(SKCodec codec, string path)
        {
            var total = codec.FrameCount;
            var count = Math.Clamp(total, 1, MaxFrames);
            if (count < total)
            {
                Logger.Info($"{path} has {total} frames; playing the first {count}.");
            }
            var infos = new SKCodecFrameInfo[count];
            for (var i = 0; i < count; i++)
            {
                if (!codec.GetFrameInfo(i, out infos[i]))
                {
                    if (i == 0)
                    {
                        return [new SKCodecFrameInfo { RequiredFrame = -1, DisposalMethod = SKCodecAnimationDisposalMethod.Keep }];
                    }
                    return infos[..i];
                }
            }
            return infos;
        }

        /// <summary>Copies the pixels of one bitmap into another of the same size, without allocating.</summary>
        private static void Copy(SKBitmap from, SKBitmap to)
        {
            using var source = from.PeekPixels();
            using var destination = to.PeekPixels();
            if (!source.ReadPixels(destination))
            {
                throw new AnimatedImageException("A frame could not be copied.");
            }
        }

        /// <summary>
        /// The composed frame to decode frame <paramref name="index"/> over: a frame from its required frame on, not
        /// one that is itself taken away again, held in the canvas or the saved copy. -1 when the frame needs no
        /// earlier one, or none is at hand (the codec then decodes the frames it needs first).
        /// </summary>
        internal static int PriorFrame(IReadOnlyList<SKCodecFrameInfo> frames, int index, int canvasFrame, int savedFrame)
        {
            var required = frames[index].RequiredFrame;
            if (required < 0)
            {
                return -1;
            }
            bool Usable(int frame) => frame >= required && frame < index
                && frames[frame].DisposalMethod != SKCodecAnimationDisposalMethod.RestorePrevious;
            if (canvasFrame >= 0 && Usable(canvasFrame))
            {
                return canvasFrame;
            }
            if (savedFrame >= 0 && Usable(savedFrame))
            {
                return savedFrame;
            }
            return -1;
        }
    }
}
