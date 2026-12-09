using lively.Models.Message;
using Newtonsoft.Json.Linq;

namespace lively.Models.LivelyControls
{
    /// <summary>
    /// One entry of LivelyProperties.json: the key is the property name, the value an object with "type" and
    /// type-specific fields. Read straight from the JSON so unknown fields are never lost.
    /// </summary>
    public abstract class LivelyControl
    {
        protected LivelyControl(string name, JToken source)
        {
            Name = name;
            var obj = source as JObject;
            if (obj != null)
            {
                Type = ReadString(obj["type"]);
                Text = ReadString(obj["text"]);
                Help = ReadString(obj["help"]);
                CurrentValue = obj["value"];
            }
        }

        /// <summary>Property name (the key in the file).</summary>
        public string Name { get; }

        /// <summary>The "type" field as written in the file, null when missing.</summary>
        public string Type { get; }

        /// <summary>Caption shown next to the control, null when missing.</summary>
        public string Text { get; }

        /// <summary>Tooltip, null when missing.</summary>
        public string Help { get; }

        /// <summary>The control's "value" token, null when the file has none.</summary>
        public JToken CurrentValue { get; internal set; }

        /// <summary>False for controls the user cannot change (label, unknown types).</summary>
        public virtual bool IsSettable => true;

        /// <summary>
        /// True when a validated value is written back to the file. False for buttons (their "value" is the
        /// label) and for controls that are not settable.
        /// </summary>
        public virtual bool StoresValue => IsSettable;

        /// <summary>
        /// Checks a value from the user and returns the normalised value to store.
        /// </summary>
        /// <exception cref="LivelyPropertyException">The value is not accepted; the message names the property.</exception>
        public abstract JToken ValidateValue(JToken value, string wallpaperFolder);

        /// <summary>
        /// The player message carrying a value already returned by <see cref="ValidateValue"/>.
        /// </summary>
        public abstract IpcMessage CreateMessage(JToken value, string wallpaperFolder);

        protected LivelyPropertyException Invalid(string reason)
        {
            return new LivelyPropertyException("Property \"" + Name + "\": " + reason);
        }

        protected static string ReadString(JToken token)
        {
            return token != null && token.Type == JTokenType.String ? (string)token : null;
        }

        protected static double? ReadNumber(JToken token)
        {
            if (token == null || (token.Type != JTokenType.Integer && token.Type != JTokenType.Float))
            {
                return null;
            }
            var number = (double)token;
            return double.IsNaN(number) || double.IsInfinity(number) ? (double?)null : number;
        }

        /// <summary>
        /// Builds the control class for one entry; unknown types and non-object entries give <see cref="UnknownControl"/>.
        /// </summary>
        internal static LivelyControl Create(string name, JToken source)
        {
            var obj = source as JObject;
            var type = obj == null ? null : ReadString(obj["type"]);
            switch (type == null ? null : type.ToLowerInvariant())
            {
                case "slider": return new SliderControl(name, obj);
                case "textbox": return new TextboxControl(name, obj);
                case "dropdown": return new DropdownControl(name, obj);
                case "scalerdropdown": return new ScalerDropdownControl(name, obj);
                case "folderdropdown": return new FolderDropdownControl(name, obj);
                case "button": return new ButtonControl(name, obj);
                case "color": return new ColorControl(name, obj);
                case "checkbox": return new CheckboxControl(name, obj);
                case "label": return new LabelControl(name, obj);
                default: return new UnknownControl(name, source);
            }
        }
    }
}
