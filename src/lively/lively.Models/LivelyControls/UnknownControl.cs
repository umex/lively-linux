using lively.Models.Message;
using Newtonsoft.Json.Linq;

namespace lively.Models.LivelyControls
{
    /// <summary>An entry with an unknown or missing type, or that is not an object: kept in the file, not settable.</summary>
    public class UnknownControl : LivelyControl
    {
        internal UnknownControl(string name, JToken source) : base(name, source) { }

        public override bool IsSettable => false;

        public override JToken ValidateValue(JToken value, string wallpaperFolder)
        {
            throw Invalid("type \"" + Type + "\" is not supported.");
        }

        public override IpcMessage CreateMessage(JToken value, string wallpaperFolder)
        {
            throw Invalid("type \"" + Type + "\" is not supported.");
        }
    }
}
