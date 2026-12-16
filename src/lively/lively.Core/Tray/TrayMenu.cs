using Tmds.DBus.Protocol;

namespace lively.Core.Tray
{
    /// <summary>What the tray menu and the tooltip show: the labels and enabled states follow it.</summary>
    /// <param name="Paused">The user paused the wallpapers: the pause entry reads "Resume wallpapers".</param>
    /// <param name="HasWallpapers">At least one wallpaper runs: "Close all wallpapers" is enabled.</param>
    /// <param name="AutoPaused">
    /// Why the wallpapers are paused automatically, as the tooltip says it ("on battery, power saver"); null while no
    /// automatic pause reason is active. The menu does not show it: its pause entry is the user's pause.
    /// </param>
    public readonly record struct TrayMenuState(bool Paused, bool HasWallpapers, string? AutoPaused = null);

    /// <summary>One entry of the tray menu, with its com.canonical.dbusmenu properties.</summary>
    public sealed record TrayMenuItem(int Id, string Label, bool Enabled = true, string? IconName = null, bool IsSeparator = false)
    {
        /// <summary>
        /// The properties the host reads: <c>type</c> for the separator, else <c>label</c>, <c>enabled</c> and
        /// <c>icon-name</c> when there is an icon. Properties left out have the defaults of the dbusmenu
        /// specification (a visible, enabled, standard entry).
        /// </summary>
        /// <param name="names">Only these properties; null or empty for all of them.</param>
        public Dictionary<string, VariantValue> Properties(IReadOnlyCollection<string>? names = null)
        {
            var all = new Dictionary<string, VariantValue>(StringComparer.Ordinal);
            if (IsSeparator)
            {
                all["type"] = "separator";
            }
            else
            {
                all["label"] = Label;
                all["enabled"] = Enabled;
                if (IconName != null)
                {
                    all["icon-name"] = IconName;
                }
            }
            return TrayMenu.Filter(all, names);
        }
    }

    /// <summary>
    /// The tray icon's menu as com.canonical.dbusmenu sees it: a root (id 0) whose children are the entries below,
    /// in this order. The ids never change; only labels and enabled states follow <see cref="TrayMenuState"/>.
    /// </summary>
    public static class TrayMenu
    {
        public const int RootId = 0;
        public const int OpenId = 1;
        public const int PauseId = 2;
        public const int CloseAllId = 3;
        public const int SeparatorId = 4;
        public const int QuitId = 5;

        public const string OpenLabel = "Open Lively";
        public const string PauseLabel = "Pause wallpapers";
        public const string ResumeLabel = "Resume wallpapers";
        public const string CloseAllLabel = "Close all wallpapers";
        public const string QuitLabel = "Quit";

        /// <summary>The root's properties: its children are shown as a submenu.</summary>
        private static readonly Dictionary<string, VariantValue> RootProperties = new(StringComparer.Ordinal)
        {
            ["children-display"] = "submenu",
        };

        /// <summary>The entries under the root, in menu order.</summary>
        public static IReadOnlyList<TrayMenuItem> Items(TrayMenuState state) =>
        [
            new(OpenId, OpenLabel),
            state.Paused
                ? new(PauseId, ResumeLabel, IconName: "media-playback-start")
                : new(PauseId, PauseLabel, IconName: "media-playback-pause"),
            new(CloseAllId, CloseAllLabel, Enabled: state.HasWallpapers, IconName: "window-close"),
            new(SeparatorId, string.Empty, IsSeparator: true),
            new(QuitId, QuitLabel, IconName: "application-exit"),
        ];

        /// <summary>True for the root and the entries' ids.</summary>
        public static bool Exists(int id) => id is >= RootId and <= QuitId;

        /// <summary>
        /// GetLayout's <c>(ia{sv}av)</c>: the node <paramref name="parentId"/>, its properties and its children, each
        /// child a variant holding a node of the same shape.
        /// </summary>
        /// <param name="recursionDepth">-1 for the whole tree, 0 for the node without children, 1 for its children
        /// without theirs.</param>
        /// <param name="propertyNames">Only these properties on every node; empty for all of them.</param>
        /// <exception cref="ArgumentException">There is no entry with this id.</exception>
        public static (int Id, Dictionary<string, VariantValue> Properties, VariantValue[] Children) Layout(
            TrayMenuState state, int parentId, int recursionDepth, IReadOnlyCollection<string>? propertyNames)
        {
            if (parentId == RootId)
            {
                var children = recursionDepth == 0
                    ? []
                    : Items(state).Select(item => Node(item.Id, item.Properties(propertyNames))).ToArray();
                return (RootId, Filter(RootProperties, propertyNames), children);
            }
            // The entries have no children.
            var entry = Find(state, parentId);
            return (entry.Id, entry.Properties(propertyNames), []);
        }

        /// <summary>The properties of one node, filtered as in <see cref="Layout"/>.</summary>
        /// <exception cref="ArgumentException">There is no entry with this id.</exception>
        public static Dictionary<string, VariantValue> Properties(TrayMenuState state, int id, IReadOnlyCollection<string>? propertyNames = null)
        {
            return id == RootId ? Filter(RootProperties, propertyNames) : Find(state, id).Properties(propertyNames);
        }

        /// <summary>
        /// The entries whose properties differ between <paramref name="before"/> and <paramref name="after"/>, with
        /// all their properties (ItemsPropertiesUpdated). Properties are never removed: an entry keeps the same set.
        /// </summary>
        public static (int Id, Dictionary<string, VariantValue> Properties)[] Changes(TrayMenuState before, TrayMenuState after)
        {
            if (before == after)
            {
                return [];
            }
            return Items(before).Zip(Items(after))
                .Where(pair => pair.First != pair.Second)
                .Select(pair => (pair.Second.Id, pair.Second.Properties()))
                .ToArray();
        }

        internal static Dictionary<string, VariantValue> Filter(Dictionary<string, VariantValue> all, IReadOnlyCollection<string>? names)
        {
            if (names == null || names.Count == 0)
            {
                return new Dictionary<string, VariantValue>(all, StringComparer.Ordinal);
            }
            return all.Where(p => names.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        }

        private static TrayMenuItem Find(TrayMenuState state, int id)
        {
            return Items(state).FirstOrDefault(i => i.Id == id)
                ?? throw new ArgumentException($"The tray menu has no entry {id}.", nameof(id));
        }

        /// <summary>A leaf node as a child variant: <c>(ia{sv}av)</c> with no children.</summary>
        private static VariantValue Node(int id, Dictionary<string, VariantValue> properties)
        {
            return VariantValue.Struct(id, new Dict<string, VariantValue>(properties), VariantValue.ArrayOfVariant(Array.Empty<VariantValue>()));
        }
    }
}
