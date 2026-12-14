using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using lively.Helpers;
using SkiaSharp;

namespace lively.Views.Controls
{
    /// <summary>
    /// Plays an animated GIF or WebP while <see cref="IsActive"/> is true, and draws nothing otherwise, so that what
    /// lies below (a thumbnail) shows. Frames are decoded off the UI thread at the size the control is shown at,
    /// and freed again when it stops. A file that cannot be played is logged once and leaves the control empty;
    /// other failures are logged and tried again the next time.
    /// </summary>
    public class AnimatedPreview : Control
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        public static readonly StyledProperty<string?> SourceProperty =
            AvaloniaProperty.Register<AnimatedPreview, string?>(nameof(Source));

        public static readonly StyledProperty<bool> IsActiveProperty =
            AvaloniaProperty.Register<AnimatedPreview, bool>(nameof(IsActive));

        public static readonly StyledProperty<Stretch> StretchProperty =
            AvaloniaProperty.Register<AnimatedPreview, Stretch>(nameof(Stretch), Stretch.UniformToFill);

        // Files that could not be played, with their modification time then: not tried again until they change.
        private static readonly Dictionary<string, DateTime> Unplayable = new(StringComparer.Ordinal);

        private CancellationTokenSource? loading;
        private AnimatedImage<Bitmap>? animation;
        private AnimationTimeline? timeline;
        private IDisposable? nextFrame;
        // Set while the control should play but has no size yet to decode at.
        private bool waitingForSize;

        static AnimatedPreview()
        {
            AffectsRender<AnimatedPreview>(StretchProperty);
        }

        /// <summary>Path of the picture to play.</summary>
        public string? Source
        {
            get => GetValue(SourceProperty);
            set => SetValue(SourceProperty, value);
        }

        /// <summary>Plays while true; false stops and frees the frames.</summary>
        public bool IsActive
        {
            get => GetValue(IsActiveProperty);
            set => SetValue(IsActiveProperty, value);
        }

        /// <summary>How the frames fill the control; <see cref="Stretch.UniformToFill"/> like the library's thumbnails.</summary>
        public Stretch Stretch
        {
            get => GetValue(StretchProperty);
            set => SetValue(StretchProperty, value);
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property == SourceProperty || change.Property == IsActiveProperty)
            {
                Restart();
            }
            else if (change.Property == BoundsProperty
                && change.GetOldValue<Rect>().Size != change.GetNewValue<Rect>().Size
                && (waitingForSize || loading != null || animation != null))
            {
                // Decoded at the size the control has; a new size decodes again.
                Restart();
            }
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            Restart();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            Stop();
            base.OnDetachedFromVisualTree(e);
        }

        public override void Render(DrawingContext context)
        {
            if (animation == null || timeline == null || Bounds.Width <= 0 || Bounds.Height <= 0)
            {
                return;
            }
            var frame = animation.Frames[timeline.Frame];
            // As Image draws: scaled by Stretch, centred, cut to the control.
            var viewPort = new Rect(Bounds.Size);
            var sourceSize = frame.Size;
            var scale = Stretch.CalculateScaling(Bounds.Size, sourceSize, StretchDirection.Both);
            var destination = viewPort.CenterRect(new Rect(sourceSize * scale)).Intersect(viewPort);
            var source = new Rect(sourceSize).CenterRect(new Rect(destination.Size / scale));
            context.DrawImage(frame, source, destination);
        }

        private void Restart()
        {
            Stop();
            var path = Source;
            if (!IsActive || string.IsNullOrEmpty(path) || VisualRoot == null || IsUnplayable(path))
            {
                return;
            }
            var target = TargetPixelSize();
            if (target.Width <= 0 || target.Height <= 0)
            {
                // Not laid out yet: without a size the frames would be decoded at the picture's size.
                waitingForSize = true;
                return;
            }
            var cts = new CancellationTokenSource();
            loading = cts;
            _ = LoadAsync(path, target, cts);
        }

        /// <summary>Stops playing, cancels a decode in progress and frees the frames.</summary>
        private void Stop()
        {
            waitingForSize = false;
            loading?.Cancel();
            loading = null;
            nextFrame?.Dispose();
            nextFrame = null;
            timeline = null;
            if (animation != null)
            {
                var frames = animation;
                animation = null;
                InvalidateVisual();
                frames.Dispose();
            }
        }

        private async Task LoadAsync(string path, SKSizeI target, CancellationTokenSource cts)
        {
            try
            {
                var decoded = await Task.Run(() => AnimatedImageDecoder.Decode(path, target, ToBitmap, cts.Token), cts.Token);
                if (loading != cts)
                {
                    // Stopped while the last frame was decoded.
                    decoded.Dispose();
                    return;
                }
                loading = null;
                animation = decoded;
                timeline = new AnimationTimeline(decoded.Durations, decoded.RepetitionCount);
                InvalidateVisual();
                ScheduleNextFrame();
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
            }
            catch (AnimatedImageException e)
            {
                Logger.Warn($"Not playing the preview: {e.Message}");
                MarkUnplayable(path);
                if (loading == cts)
                {
                    loading = null;
                }
            }
            catch (Exception e)
            {
                // Perhaps passing (memory, a network folder): the thumbnail stays and the next hover tries again.
                Logger.Warn($"Not playing the preview {path}: {e}");
                if (loading == cts)
                {
                    loading = null;
                }
            }
            finally
            {
                cts.Dispose();
            }
        }

        private void ScheduleNextFrame()
        {
            if (timeline is not { IsFinished: false } current)
            {
                return;
            }
            nextFrame = DispatcherTimer.RunOnce(() =>
            {
                nextFrame = null;
                if (timeline != current)
                {
                    return;
                }
                if (current.Advance())
                {
                    InvalidateVisual();
                }
                ScheduleNextFrame();
            }, current.Duration, DispatcherPriority.Render);
        }

        /// <summary>The control's size in device pixels; the frames are decoded to cover it.</summary>
        private SKSizeI TargetPixelSize()
        {
            var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
            return new SKSizeI((int)Math.Ceiling(Bounds.Width * scaling), (int)Math.Ceiling(Bounds.Height * scaling));
        }

        /// <summary>A copy of a decoded frame; Avalonia's Skia backend lets bitmaps be made on any thread.</summary>
        private static Bitmap ToBitmap(SKBitmap frame) =>
            new(PixelFormat.Bgra8888, AlphaFormat.Premul, frame.GetPixels(), new PixelSize(frame.Width, frame.Height),
                new Vector(96, 96), frame.RowBytes);

        private static bool IsUnplayable(string path) =>
            Unplayable.TryGetValue(path, out var modified) && modified == LastWriteTime(path);

        private static void MarkUnplayable(string path) => Unplayable[path] = LastWriteTime(path);

        private static DateTime LastWriteTime(string path)
        {
            try
            {
                return File.GetLastWriteTimeUtc(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return DateTime.MinValue;
            }
        }
    }
}
