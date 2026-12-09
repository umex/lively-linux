using lively.Models.Message;
using Newtonsoft.Json.Linq;

namespace lively.Models.LivelyControls
{
    /// <summary>"scalerDropdown": a dropdown whose message is lp_dropdown_scaler.</summary>
    public class ScalerDropdownControl : DropdownControl
    {
        internal ScalerDropdownControl(string name, JObject source) : base(name, source) { }

        public override IpcMessage CreateMessage(JToken value, string wallpaperFolder)
        {
            return new LivelyDropdownScaler { Name = Name, Value = (int)value };
        }
    }
}
