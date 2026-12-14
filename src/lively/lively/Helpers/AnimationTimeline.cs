using System;
using System.Collections.Generic;

namespace lively.Helpers
{
    /// <summary>
    /// Which frame of an animation shows and for how long: frame after frame, from the last back to the first as
    /// often as the picture repeats, then the last frame stays. Has no timer; the player calls <see cref="Advance"/>
    /// once <see cref="Duration"/> has passed.
    /// </summary>
    public sealed class AnimationTimeline
    {
        /// <summary>Stored durations up to this are shown as <see cref="ShortFrameDuration"/>, as browsers do.</summary>
        public static readonly TimeSpan ShortFrameLimit = TimeSpan.FromMilliseconds(10);

        /// <summary>How long a frame shows whose stored duration is <see cref="ShortFrameLimit"/> or less.</summary>
        public static readonly TimeSpan ShortFrameDuration = TimeSpan.FromMilliseconds(100);

        private readonly IReadOnlyList<TimeSpan> durations;
        private readonly int repetitionCount;
        private int repetitions;

        /// <param name="durations">The stored duration of each frame.</param>
        /// <param name="repetitionCount">Repetitions after the first play: -1 for ever, 0 plays once.</param>
        public AnimationTimeline(IReadOnlyList<TimeSpan> durations, int repetitionCount)
        {
            if (durations.Count == 0)
            {
                throw new ArgumentException("An animation has at least one frame.", nameof(durations));
            }
            this.durations = durations;
            this.repetitionCount = repetitionCount;
            // One frame has nothing to change to.
            IsFinished = durations.Count == 1;
        }

        /// <summary>The frame that shows.</summary>
        public int Frame { get; private set; }

        /// <summary>How long <see cref="Frame"/> shows before <see cref="Advance"/> is due.</summary>
        public TimeSpan Duration => FrameDuration(durations[Frame]);

        /// <summary>True once the last play has ended: <see cref="Frame"/> stays.</summary>
        public bool IsFinished { get; private set; }

        /// <summary>
        /// The duration a frame shows for: 0 and other durations of up to 10 ms (which old encoders wrote to mean
        /// "as fast as possible") become 100 ms, as in Chromium and Firefox.
        /// </summary>
        public static TimeSpan FrameDuration(TimeSpan stored) => stored <= ShortFrameLimit ? ShortFrameDuration : stored;

        /// <summary>Moves to the next frame.</summary>
        /// <returns>False when the animation has finished; the frame then stays.</returns>
        public bool Advance()
        {
            if (IsFinished)
            {
                return false;
            }
            if (Frame + 1 < durations.Count)
            {
                Frame++;
                return true;
            }
            if (repetitionCount < 0)
            {
                Frame = 0;
                return true;
            }
            if (repetitions < repetitionCount)
            {
                repetitions++;
                Frame = 0;
                return true;
            }
            IsFinished = true;
            return false;
        }
    }
}
