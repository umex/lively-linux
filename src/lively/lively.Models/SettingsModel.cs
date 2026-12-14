using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;

namespace lively.Models
{

    [Serializable]
    public class SettingsModel
    {
        public string AppVersion { get; set; }
        public string Language { get; set; }
        public bool Startup { get; set; }
        public bool IsFirstRun { get; set; }
        /// <summary>Volume of every running wallpaper, 0-100. 0 (muted) by default.</summary>
        public int WallpaperVolume { get; set; } = 0;
        /// <summary>
        /// True when a library tile plays its animated preview while the pointer is over it. On by default; a settings
        /// file written before this setting existed also gets true.
        /// </summary>
        public bool AnimatedPreviews { get; set; } = true;
        /// <summary>
        /// True when lively-daemon shows its icon in the system tray. On by default; a settings file written before this
        /// setting existed also gets true.
        /// </summary>
        public bool ShowTrayIcon { get; set; } = true;

        public SettingsModel()
        {
            AppVersion = Assembly.GetExecutingAssembly().GetName().Version.ToString();
            IsFirstRun = false;
            Startup = false;

            try
            {
                Language = CultureInfo.CurrentCulture.Name;
            }
            catch (ArgumentNullException)
            {
                Language = "en";
            }
        }
    }
}
