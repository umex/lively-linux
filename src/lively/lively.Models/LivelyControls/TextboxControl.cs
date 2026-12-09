using lively.Models.Message;
using Newtonsoft.Json.Linq;

namespace lively.Models.LivelyControls
{
    /// <summary>"textbox": free text.</summary>
    public class TextboxControl : LivelyControl
    {
        public const int MaxLength = 4096;

        internal TextboxControl(string name, JObject source) : base(name, source) { }

        public override JToken ValidateValue(JToken value, string wallpaperFolder)
        {
            if (value == null || value.Type != JTokenType.String)
            {
                throw Invalid("a textbox value must be a string.");
            }
            if (((string)value).Length > MaxLength)
            {
                throw Invalid("the text is longer than " + MaxLength + " characters.");
            }
            return new JValue((string)value);
        }

        public override IpcMessage CreateMessage(JToken value, string wallpaperFolder)
        {
            return new LivelyTextBox { Name = Name, Value = (string)value };
        }
    }
}
