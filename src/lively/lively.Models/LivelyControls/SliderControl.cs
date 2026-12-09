using System;
using lively.Models.Message;
using Newtonsoft.Json.Linq;

namespace lively.Models.LivelyControls
{
    /// <summary>"slider": a number in [min, max] moved by step (1 when missing or not positive).</summary>
    public class SliderControl : LivelyControl
    {
        internal SliderControl(string name, JObject source) : base(name, source)
        {
            Min = ReadNumber(source["min"]) ?? 0;
            Max = ReadNumber(source["max"]) ?? 0;
            var step = ReadNumber(source["step"]);
            Step = step.HasValue && step.Value > 0 ? step.Value : 1;
        }

        public double Min { get; }
        public double Max { get; }
        public double Step { get; }

        public override JToken ValidateValue(JToken value, string wallpaperFolder)
        {
            var number = ReadNumber(value);
            if (!number.HasValue)
            {
                throw Invalid("a slider value must be a finite number.");
            }
            var clamped = number.Value;
            // A file with max below min has no usable range: keep the value rather than pick a bound.
            if (Max >= Min)
            {
                clamped = Math.Min(Math.Max(clamped, Min), Max);
            }
            return new JValue(clamped);
        }

        public override IpcMessage CreateMessage(JToken value, string wallpaperFolder)
        {
            return new LivelySlider { Name = Name, Value = (double)value, Step = Step };
        }
    }
}
