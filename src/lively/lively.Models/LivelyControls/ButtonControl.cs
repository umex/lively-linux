using lively.Models.Message;
using Newtonsoft.Json.Linq;

namespace lively.Models.LivelyControls
{
    /// <summary>"button": the value is its label; pressing it sends lp_button and stores nothing.</summary>
    public class ButtonControl : LivelyControl
    {
        internal ButtonControl(string name, JObject source) : base(name, source) { }

        public override bool StoresValue => false;

        public override JToken ValidateValue(JToken value, string wallpaperFolder)
        {
            return JValue.CreateNull();
        }

        public override IpcMessage CreateMessage(JToken value, string wallpaperFolder)
        {
            return new LivelyButton { Name = Name, IsDefault = false };
        }
    }
}
