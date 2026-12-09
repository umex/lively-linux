using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using lively.Models.LivelyControls;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace lively
{
    /// <summary>
    /// One control of the properties panel. A change made by the user is handed to the owning
    /// <see cref="WallpaperPropertiesViewModel"/>, which writes it to the core.
    /// </summary>
    public abstract class LivelyPropertyItem : ObservableObject
    {
        protected LivelyPropertyItem(WallpaperPropertiesViewModel owner, LivelyControl control)
        {
            Owner = owner;
            Name = control.Name;
            Text = control.Text ?? control.Name;
            Help = control.Help;
        }

        protected WallpaperPropertiesViewModel Owner { get; }

        /// <summary>Property name (the key in LivelyProperties.json).</summary>
        public string Name { get; }

        /// <summary>Caption: the control's "text", its name when it has none.</summary>
        public string Text { get; }

        /// <summary>Tooltip, null when the control has none.</summary>
        public string? Help { get; }

        /// <summary>True when the control is shown by this item class, so that <see cref="Update"/> can take its value.</summary>
        internal abstract bool Accepts(LivelyControl control);

        /// <summary>Takes the value (and choices) of the control, read from the core; no write follows.</summary>
        internal abstract void Update(LivelyControl control, string wallpaperFolder);

        /// <summary>The item for a control, null for an unknown type.</summary>
        internal static LivelyPropertyItem? Create(WallpaperPropertiesViewModel owner, LivelyControl control, string wallpaperFolder)
        {
            return control switch
            {
                SliderControl slider => new SliderItem(owner, slider),
                TextboxControl text => new TextItem(owner, text),
                FolderDropdownControl folder => new FolderDropdownItem(owner, folder, wallpaperFolder),
                // Includes scalerDropdown.
                DropdownControl dropdown => new DropdownItem(owner, dropdown),
                CheckboxControl checkbox => new CheckboxItem(owner, checkbox),
                ButtonControl button => new ButtonItem(owner, button),
                ColorControl color => new ColorItem(owner, color),
                LabelControl label => new LabelItem(owner, label),
                _ => null,
            };
        }

        protected static string? ReadString(JToken? token) => token is { Type: JTokenType.String } ? (string?)token : null;

        protected static double? ReadNumber(JToken? token) =>
            token is { Type: JTokenType.Integer or JTokenType.Float } ? (double)token : null;

        protected static string JsonString(string value) => JsonConvert.SerializeObject(value);
    }

    /// <summary>"slider": a number in [Min, Max] moved by Step; written after the debounce.</summary>
    public sealed class SliderItem : LivelyPropertyItem
    {
        private double value;
        private int decimals;

        internal SliderItem(WallpaperPropertiesViewModel owner, SliderControl control) : base(owner, control)
        {
            Min = control.Min;
            Max = control.Max;
            Step = control.Step;
            decimals = Math.Max(Decimals(Step), Decimals(Min));
            value = ReadNumber(control.CurrentValue) ?? Min;
        }

        public double Min { get; private set; }
        public double Max { get; private set; }
        public double Step { get; private set; }

        public double Value
        {
            get => value;
            set
            {
                // Rounded to the step's decimals: a slider snapping to 0.1 steps yields 0.30000000000000004.
                if (!double.IsFinite(value) || !SetProperty(ref this.value, Math.Round(value, decimals)))
                {
                    return;
                }
                OnPropertyChanged(nameof(ValueText));
                Owner.Write(this, this.value.ToString("R", CultureInfo.InvariantCulture), debounce: true);
            }
        }

        public string ValueText => value.ToString("0.##########", CultureInfo.CurrentCulture);

        internal override bool Accepts(LivelyControl control) => control is SliderControl;

        internal override void Update(LivelyControl control, string wallpaperFolder)
        {
            var slider = (SliderControl)control;
            if (Min != slider.Min || Max != slider.Max || Step != slider.Step)
            {
                Min = slider.Min;
                Max = slider.Max;
                Step = slider.Step;
                decimals = Math.Max(Decimals(Step), Decimals(Min));
                OnPropertyChanged(nameof(Min));
                OnPropertyChanged(nameof(Max));
                OnPropertyChanged(nameof(Step));
            }
            if (ReadNumber(slider.CurrentValue) is { } number && SetProperty(ref value, number, nameof(Value)))
            {
                OnPropertyChanged(nameof(ValueText));
            }
        }

        private static int Decimals(double number)
        {
            var text = Math.Abs(number).ToString("R", CultureInfo.InvariantCulture);
            if (text.Contains('E'))
            {
                return 10;
            }
            var dot = text.IndexOf('.');
            return dot < 0 ? 0 : Math.Min(text.Length - dot - 1, 10);
        }
    }

    /// <summary>"textbox": free text; written after the debounce.</summary>
    public sealed class TextItem : LivelyPropertyItem
    {
        private string value;

        internal TextItem(WallpaperPropertiesViewModel owner, TextboxControl control) : base(owner, control)
        {
            value = ReadString(control.CurrentValue) ?? string.Empty;
        }

        public string Value
        {
            get => value;
            set
            {
                if (SetProperty(ref this.value, value ?? string.Empty))
                {
                    Owner.Write(this, JsonString(this.value), debounce: true);
                }
            }
        }

        internal override bool Accepts(LivelyControl control) => control is TextboxControl;

        internal override void Update(LivelyControl control, string wallpaperFolder)
        {
            if (ReadString(control.CurrentValue) is { } text)
            {
                SetProperty(ref value, text, nameof(Value));
            }
        }
    }

    /// <summary>"dropdown" and "scalerDropdown": the value is the selected index; written at once.</summary>
    public sealed class DropdownItem : LivelyPropertyItem
    {
        private IReadOnlyList<string> items;
        private int selectedIndex;

        internal DropdownItem(WallpaperPropertiesViewModel owner, DropdownControl control) : base(owner, control)
        {
            items = control.Items;
            selectedIndex = ReadIndex(control);
        }

        public IReadOnlyList<string> Items
        {
            get => items;
            private set => SetProperty(ref items, value);
        }

        public int SelectedIndex
        {
            get => selectedIndex;
            set
            {
                // -1 comes from the ComboBox while its items are replaced: nothing to write.
                if (SetProperty(ref selectedIndex, value) && value >= 0)
                {
                    Owner.Write(this, value.ToString(CultureInfo.InvariantCulture), debounce: false);
                }
            }
        }

        internal override bool Accepts(LivelyControl control) => control is DropdownControl;

        internal override void Update(LivelyControl control, string wallpaperFolder)
        {
            var dropdown = (DropdownControl)control;
            if (!Equal(items, dropdown.Items))
            {
                Items = dropdown.Items;
            }
            SelectedIndex = ReadIndex(dropdown);
        }

        private static int ReadIndex(DropdownControl control)
        {
            var token = control.CurrentValue;
            if (token is not { Type: JTokenType.Integer })
            {
                return -1;
            }
            var index = (long)token;
            return index >= 0 && index < control.Items.Length ? (int)index : -1;
        }

        internal static bool Equal(IReadOnlyList<string> a, IReadOnlyList<string> b)
        {
            if (a.Count != b.Count)
            {
                return false;
            }
            for (var i = 0; i < a.Count; i++)
            {
                if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
                {
                    return false;
                }
            }
            return true;
        }
    }

    /// <summary>"folderDropdown": a file of the wallpaper's folder matching the filter; written at once.</summary>
    public sealed class FolderDropdownItem : LivelyPropertyItem
    {
        private IReadOnlyList<string> files;
        private string? selectedFile;

        internal FolderDropdownItem(WallpaperPropertiesViewModel owner, FolderDropdownControl control, string wallpaperFolder)
            : base(owner, control)
        {
            files = ListFiles(control, wallpaperFolder);
            selectedFile = ReadString(control.CurrentValue);
        }

        public IReadOnlyList<string> Files
        {
            get => files;
            private set => SetProperty(ref files, value);
        }

        public string? SelectedFile
        {
            get => selectedFile;
            set
            {
                // null comes from the ComboBox while its items are replaced: nothing to write.
                if (SetProperty(ref selectedFile, value) && value != null)
                {
                    Owner.Write(this, JsonString(value), debounce: false);
                }
            }
        }

        internal override bool Accepts(LivelyControl control) => control is FolderDropdownControl;

        internal override void Update(LivelyControl control, string wallpaperFolder)
        {
            var folder = (FolderDropdownControl)control;
            var listed = ListFiles(folder, wallpaperFolder);
            if (!DropdownItem.Equal(files, listed))
            {
                Files = listed;
            }
            SelectedFile = ReadString(folder.CurrentValue);
        }

        private static IReadOnlyList<string> ListFiles(FolderDropdownControl control, string wallpaperFolder)
        {
            try
            {
                return control.ListFiles(wallpaperFolder);
            }
            catch (LivelyPropertyException)
            {
                return [];
            }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
            {
                return [];
            }
        }
    }

    /// <summary>"checkbox": true or false; written at once.</summary>
    public sealed class CheckboxItem : LivelyPropertyItem
    {
        private bool isChecked;

        internal CheckboxItem(WallpaperPropertiesViewModel owner, CheckboxControl control) : base(owner, control)
        {
            isChecked = control.CurrentValue is { Type: JTokenType.Boolean } token && (bool)token;
        }

        public bool IsChecked
        {
            get => isChecked;
            set
            {
                if (SetProperty(ref isChecked, value))
                {
                    Owner.Write(this, value ? "true" : "false", debounce: false);
                }
            }
        }

        internal override bool Accepts(LivelyControl control) => control is CheckboxControl;

        internal override void Update(LivelyControl control, string wallpaperFolder)
        {
            if (control.CurrentValue is { Type: JTokenType.Boolean } token)
            {
                SetProperty(ref isChecked, (bool)token, nameof(IsChecked));
            }
        }
    }

    /// <summary>"button": its value is the label; pressing it sends null.</summary>
    public sealed class ButtonItem : LivelyPropertyItem
    {
        private string label;

        internal ButtonItem(WallpaperPropertiesViewModel owner, ButtonControl control) : base(owner, control)
        {
            label = ReadString(control.CurrentValue) ?? Text;
            PressCommand = new RelayCommand(() => Owner.Write(this, "null", debounce: false));
        }

        public string Label
        {
            get => label;
            private set => SetProperty(ref label, value);
        }

        public IRelayCommand PressCommand { get; }

        internal override bool Accepts(LivelyControl control) => control is ButtonControl;

        internal override void Update(LivelyControl control, string wallpaperFolder)
        {
            Label = ReadString(control.CurrentValue) ?? Text;
        }
    }

    /// <summary>"color": "#RRGGBB"; written after the debounce, without alpha.</summary>
    public sealed class ColorItem : LivelyPropertyItem
    {
        private Color color;

        internal ColorItem(WallpaperPropertiesViewModel owner, ColorControl control) : base(owner, control)
        {
            color = Parse(ReadString(control.CurrentValue)) ?? Colors.Black;
        }

        public Color Color
        {
            get => color;
            set
            {
                if (SetProperty(ref color, value))
                {
                    Owner.Write(this, JsonString(Hex), debounce: true);
                }
            }
        }

        /// <summary>The colour as stored: "#RRGGBB", upper case.</summary>
        public string Hex => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

        internal override bool Accepts(LivelyControl control) => control is ColorControl;

        internal override void Update(LivelyControl control, string wallpaperFolder)
        {
            if (Parse(ReadString(control.CurrentValue)) is { } parsed)
            {
                SetProperty(ref color, parsed, nameof(Color));
            }
        }

        private static Color? Parse(string? hex)
        {
            if (hex is not { Length: 7 } || hex[0] != '#'
                || !uint.TryParse(hex.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb))
            {
                return null;
            }
            return Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        }
    }

    /// <summary>"label": read-only text.</summary>
    public sealed class LabelItem : LivelyPropertyItem
    {
        private string value;

        internal LabelItem(WallpaperPropertiesViewModel owner, LabelControl control) : base(owner, control)
        {
            value = Read(control);
        }

        public string Value
        {
            get => value;
            private set => SetProperty(ref this.value, value);
        }

        internal override bool Accepts(LivelyControl control) => control is LabelControl;

        internal override void Update(LivelyControl control, string wallpaperFolder) => Value = Read(control);

        private static string Read(LivelyControl control) =>
            ReadString(control.CurrentValue) ?? control.CurrentValue?.ToString() ?? control.Text ?? string.Empty;
    }
}
