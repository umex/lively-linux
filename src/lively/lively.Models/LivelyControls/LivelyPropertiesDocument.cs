using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace lively.Models.LivelyControls
{
    /// <summary>
    /// A LivelyProperties.json file: the controls in file order over the original JSON, which is edited in place
    /// so unknown fields and the key order survive a write.
    /// </summary>
    public sealed class LivelyPropertiesDocument
    {
        /// <summary>Name of the lp_button (IsDefault = true) sent after "Restore default", as upstream does.</summary>
        public const string ResetButtonName = "lively_default_settings_reload";

        private readonly JObject root;
        private readonly List<LivelyControl> controls;

        private LivelyPropertiesDocument(JObject root)
        {
            this.root = root;
            controls = root.Properties().Select(property => LivelyControl.Create(property.Name, property.Value)).ToList();
        }

        /// <summary>Controls in file order.</summary>
        public IReadOnlyList<LivelyControl> Controls => controls;

        /// <exception cref="LivelyPropertyException">Invalid JSON or a root that is not an object.</exception>
        public static LivelyPropertiesDocument Parse(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                throw new LivelyPropertyException("LivelyProperties.json is empty.");
            }
            JToken token;
            try
            {
                // Dates stay strings: a textbox holding "2024-01-01" must round trip unchanged.
                using (var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None })
                {
                    token = JToken.ReadFrom(reader);
                    while (reader.Read())
                    {
                        if (reader.TokenType != JsonToken.Comment)
                        {
                            throw new LivelyPropertyException("LivelyProperties.json has content after its root object.");
                        }
                    }
                }
            }
            catch (JsonException ex)
            {
                throw new LivelyPropertyException("LivelyProperties.json is not valid JSON: " + ex.Message, ex);
            }
            var obj = token as JObject;
            if (obj == null)
            {
                throw new LivelyPropertyException("LivelyProperties.json must be a JSON object, not " + token.Type + ".");
            }
            return new LivelyPropertiesDocument(obj);
        }

        /// <summary>The control with this name (case-sensitive, like JSON keys), or null.</summary>
        public LivelyControl Find(string name)
        {
            return controls.FirstOrDefault(control => string.Equals(control.Name, name, StringComparison.Ordinal));
        }

        /// <summary>
        /// Writes a value (already validated) to the control's "value" field. Does nothing for a button.
        /// </summary>
        /// <exception cref="LivelyPropertyException">No such control, or it is not settable.</exception>
        public void SetValue(string name, JToken value)
        {
            var control = Find(name);
            if (control == null)
            {
                throw new LivelyPropertyException("Property \"" + name + "\" does not exist.");
            }
            if (!control.IsSettable)
            {
                throw new LivelyPropertyException("Property \"" + name + "\": it cannot be set.");
            }
            if (!control.StoresValue)
            {
                return;
            }
            var obj = (JObject)root[name];
            obj["value"] = value == null ? JValue.CreateNull() : value.DeepClone();
            control.CurrentValue = obj["value"];
        }

        /// <summary>The file content, indented.</summary>
        public string ToJson()
        {
            return root.ToString(Formatting.Indented);
        }

        /// <summary>
        /// A copy of <paramref name="original"/> (the wallpaper's own file) carrying the values of
        /// <paramref name="copy"/> (the user's saved file) for every stored control present in both with the same
        /// type whose saved value the original control still accepts. Everything else keeps the original.
        /// </summary>
        public static LivelyPropertiesDocument MergeValues(LivelyPropertiesDocument original, LivelyPropertiesDocument copy, string wallpaperFolder)
        {
            if (original == null) throw new ArgumentNullException(nameof(original));
            if (copy == null) throw new ArgumentNullException(nameof(copy));

            var merged = new LivelyPropertiesDocument((JObject)original.root.DeepClone());
            foreach (var control in merged.controls.Where(control => control.StoresValue).ToList())
            {
                var saved = copy.Find(control.Name);
                if (saved == null
                    || saved.CurrentValue == null
                    || !string.Equals(saved.Type, control.Type, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                JToken value;
                try
                {
                    value = control.ValidateValue(saved.CurrentValue, wallpaperFolder);
                }
                catch (LivelyPropertyException)
                {
                    continue;
                }
                merged.SetValue(control.Name, value);
            }
            return merged;
        }
    }
}
