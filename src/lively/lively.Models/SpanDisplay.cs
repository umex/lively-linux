using System;
using System.Collections.Generic;
using System.Linq;

namespace lively.Models
{
    /// <summary>
    /// The pseudo display <see cref="DisplayMonitor.SpanId"/>: one wallpaper stretched across all
    /// <see cref="Displays"/>. Its geometry is their bounding box in the compositor's logical coordinate space.
    /// </summary>
    /// <remarks>
    /// Logical because the positions of the displays are logical (xdg_output) while their <see cref="DisplayMonitor.Width"/>
    /// and <see cref="DisplayMonitor.Height"/> are mode pixels (see WaylandOutputEnumerator): a display covers
    /// <c>X .. X + Width / Scale</c> and <c>Y .. Y + Height / Scale</c>, so a 3840x2160 display at scale 2 takes
    /// 1920x1080 of the box.
    /// </remarks>
    public sealed class SpanDisplay : DisplayMonitor
    {
        private SpanDisplay(IReadOnlyList<DisplayMonitor> displays)
        {
            Displays = displays;
        }

        /// <summary>The spanned displays, in the order given to <see cref="From"/>.</summary>
        public IReadOnlyList<DisplayMonitor> Displays { get; }

        /// <summary>
        /// The span of <paramref name="displays"/>: id <see cref="DisplayMonitor.SpanId"/>, position and size of their
        /// logical bounding box, the largest scale and refresh rate. Never primary.
        /// </summary>
        /// <exception cref="ArgumentException"><paramref name="displays"/> is empty.</exception>
        public static SpanDisplay From(IEnumerable<DisplayMonitor> displays)
        {
            if (displays == null)
            {
                throw new ArgumentNullException(nameof(displays));
            }
            var list = displays.ToList();
            if (list.Count == 0)
            {
                throw new ArgumentException("A span needs at least one display.", nameof(displays));
            }
            var left = list.Min(d => d.X);
            var top = list.Min(d => d.Y);
            var right = list.Max(d => d.X + d.Width / Math.Max(1, d.Scale));
            var bottom = list.Max(d => d.Y + d.Height / Math.Max(1, d.Scale));
            return new SpanDisplay(list.AsReadOnly())
            {
                Id = SpanId,
                Description = "All displays",
                Make = string.Empty,
                Model = string.Empty,
                X = left,
                Y = top,
                Width = right - left,
                Height = bottom - top,
                RefreshMilliHz = list.Max(d => d.RefreshMilliHz),
                Scale = list.Max(d => d.Scale),
                IsPrimary = false,
            };
        }

        /// <summary>
        /// True when every property matches and the other span has the same displays in the same order, each identical
        /// (<see cref="DisplayMonitor.IsIdenticalTo"/>).
        /// </summary>
        public override bool IsIdenticalTo(DisplayMonitor other)
        {
            return base.IsIdenticalTo(other)
                && other is SpanDisplay span
                && span.Displays.Count == Displays.Count
                && Displays.Zip(span.Displays, (a, b) => a.IsIdenticalTo(b)).All(identical => identical);
        }
    }
}
