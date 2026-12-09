using System.Text.RegularExpressions;
using lively.Models.Message;
using Newtonsoft.Json.Linq;

namespace lively.Models.LivelyControls
{
    /// <summary>"color": "#RRGGBB", stored as given.</summary>
    public class ColorControl : LivelyControl
    {
        private static readonly Regex ColorPattern = new Regex("^#[0-9A-Fa-f]{6}$", RegexOptions.CultureInvariant);

        internal ColorControl(string name, JObject source) : base(name, source) { }

        public override JToken ValidateValue(JToken value, string wallpaperFolder)
        {
            if (value == null || value.Type != JTokenType.String || !ColorPattern.IsMatch((string)value))
            {
                throw Invalid("a color must be written #RRGGBB.");
            }
            return new JValue((string)value);
        }

        public override IpcMessage CreateMessage(JToken value, string wallpaperFolder)
        {
            return new LivelyColorPicker { Name = Name, Value = (string)value };
        }
    }
}
