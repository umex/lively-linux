using lively.Models.Message;
using Newtonsoft.Json.Linq;

namespace lively.Models.LivelyControls
{
    /// <summary>"label": display text in "value", not settable.</summary>
    public class LabelControl : LivelyControl
    {
        internal LabelControl(string name, JObject source) : base(name, source) { }

        public override bool IsSettable => false;

        public override JToken ValidateValue(JToken value, string wallpaperFolder)
        {
            throw Invalid("a label cannot be set.");
        }

        public override IpcMessage CreateMessage(JToken value, string wallpaperFolder)
        {
            throw Invalid("a label has no message.");
        }
    }
}
