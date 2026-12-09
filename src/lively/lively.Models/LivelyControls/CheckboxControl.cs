using lively.Models.Message;
using Newtonsoft.Json.Linq;

namespace lively.Models.LivelyControls
{
    /// <summary>"checkbox": true or false.</summary>
    public class CheckboxControl : LivelyControl
    {
        internal CheckboxControl(string name, JObject source) : base(name, source) { }

        public override JToken ValidateValue(JToken value, string wallpaperFolder)
        {
            if (value == null || value.Type != JTokenType.Boolean)
            {
                throw Invalid("a checkbox value must be true or false.");
            }
            return new JValue((bool)value);
        }

        public override IpcMessage CreateMessage(JToken value, string wallpaperFolder)
        {
            return new LivelyCheckbox { Name = Name, Value = (bool)value };
        }
    }
}
