using System.Linq;
using lively.Models.Message;
using Newtonsoft.Json.Linq;

namespace lively.Models.LivelyControls
{
    /// <summary>"dropdown": the value is the index of the selected item.</summary>
    public class DropdownControl : LivelyControl
    {
        private static readonly string[] NoItems = new string[0];

        internal DropdownControl(string name, JObject source) : base(name, source)
        {
            var items = source["items"] as JArray;
            Items = items == null
                ? NoItems
                : items.Select(item => item.Type == JTokenType.String ? (string)item : item.ToString()).ToArray();
        }

        public string[] Items { get; }

        public override JToken ValidateValue(JToken value, string wallpaperFolder)
        {
            if (value == null || value.Type != JTokenType.Integer)
            {
                throw Invalid("a dropdown value must be an integer index.");
            }
            var index = (long)value;
            if (index < 0 || index >= Items.Length)
            {
                throw Invalid("index " + index + " is outside the " + Items.Length + " items.");
            }
            return new JValue((int)index);
        }

        public override IpcMessage CreateMessage(JToken value, string wallpaperFolder)
        {
            return new LivelyDropdown { Name = Name, Value = (int)value };
        }
    }
}
