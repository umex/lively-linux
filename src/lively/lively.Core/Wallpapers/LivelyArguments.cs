namespace lively.Core.Wallpapers
{
    /// <summary>
    /// The free-text <c>Arguments</c> of LivelyInfo.json (for example <c>"--audio --pause-event true"</c>) as player
    /// arguments. As upstream does, every option gets the <c>--wallpaper-</c> prefix: <c>--audio</c> becomes
    /// <c>--wallpaper-audio</c>.
    /// </summary>
    public static class LivelyArguments
    {
        public const string Prefix = "--wallpaper-";

        /// <summary>Options the core sets itself; a wallpaper cannot pass them (they are dropped with their value).</summary>
        private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        {
            "url", "type", "display", "geometry", "volume", "backend", "output", "desktop", "property", "span",
        };

        /// <summary>
        /// Splits on whitespace. An option (<c>--name</c>, or already <c>--wallpaper-name</c>) becomes
        /// <c>--wallpaper-name</c>; a reserved one is dropped together with its value. A token without <c>--</c> is
        /// kept only as the value directly after a kept option, else dropped.
        /// </summary>
        public static IReadOnlyList<string> ToPlayerArguments(string? arguments)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(arguments))
            {
                return result;
            }
            var afterKeptOption = false;
            foreach (var token in arguments.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (token.StartsWith("--", StringComparison.Ordinal))
                {
                    var name = token.StartsWith(Prefix, StringComparison.Ordinal) ? token[Prefix.Length..] : token[2..];
                    afterKeptOption = name.Length > 0 && !Reserved.Contains(name);
                    if (afterKeptOption)
                    {
                        result.Add(Prefix + name);
                    }
                }
                else
                {
                    if (afterKeptOption)
                    {
                        result.Add(token);
                    }
                    afterKeptOption = false;
                }
            }
            return result;
        }

        /// <summary>True when the arguments pass <c>--wallpaper-&lt;name&gt;</c>; <paramref name="name"/> is given without prefix ("audio").</summary>
        public static bool Has(string? arguments, string name)
        {
            ArgumentNullException.ThrowIfNull(name);
            return ToPlayerArguments(arguments).Contains(Prefix + name, StringComparer.Ordinal);
        }
    }
}
