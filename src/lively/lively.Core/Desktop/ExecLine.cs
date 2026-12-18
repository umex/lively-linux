using System.Globalization;
using System.Text;
using lively.Core.Wallpapers;

namespace lively.Core.Desktop
{
    /// <summary>The file a command line is written into; each has its own quoting.</summary>
    public enum ExecSyntax
    {
        /// <summary>
        /// <c>Exec=</c> of a .desktop file (Desktop Entry spec, "The Exec key"): quoting, then the string escapes and
        /// <c>%%</c> for <c>%</c>.
        /// </summary>
        DesktopEntry,

        /// <summary><c>Exec=</c> of a D-Bus .service file, parsed shell-style without further escaping.</summary>
        DBusService,

        /// <summary>
        /// <c>ExecStart=</c> of a systemd unit (systemd.service(5), "Command lines"): C-style escapes in double quotes,
        /// <c>%%</c> for <c>%</c> (specifiers) and, in the arguments only, <c>$$</c> for <c>$</c> (environment
        /// variables are not substituted in the program, where <c>$$</c> would stay as it is).
        /// </summary>
        SystemdUnit,
    }

    /// <summary>Command lines for the files the installer writes, and the launcher's <c>Exec=</c> read back.</summary>
    public static class ExecLine
    {
        // Desktop Entry spec, "The Exec key": arguments containing these must be quoted.
        private const string DesktopReservedChars = " \t\n\"'\\><~|&;$*?#()`";

        // Field codes (deprecated ones included) that are dropped: no files, URLs or icon are passed.
        private const string FieldCodes = "fFuUdDnNickvm";

        /// <summary>
        /// The command line of <paramref name="launch"/> for <paramref name="syntax"/>. Arguments that are empty or
        /// contain characters with a meaning there are double-quoted.
        /// </summary>
        public static string Quote(PlayerLaunchInfo launch, ExecSyntax syntax)
        {
            ArgumentNullException.ThrowIfNull(launch);
            var words = new[] { launch.FileName }.Concat(launch.Arguments);
            if (syntax == ExecSyntax.SystemdUnit)
            {
                // Specifiers are resolved in every word, variables only in the arguments.
                return string.Join(' ', new[] { QuoteSystemdArgument(launch.FileName).Replace("%", "%%") }
                    .Concat(launch.Arguments.Select(a => QuoteSystemdArgument(a).Replace("%", "%%").Replace("$", "$$"))));
            }
            var line = string.Join(' ', words.Select(QuoteDesktopArgument));
            // A .desktop file's string escape is applied before its quoting rule, so backslashes are doubled again.
            return syntax == ExecSyntax.DesktopEntry ? line.Replace("\\", "\\\\").Replace("%", "%%") : line;
        }

        /// <summary>
        /// Splits a .desktop file's <c>Exec=</c> value, as written in the file, into the program and its arguments:
        /// the string escapes (<c>\s \n \t \r \\</c>), then the quoting (<c>"…"</c> with <c>\" \` \$ \\</c>), then the
        /// field codes: <c>%%</c> is <c>%</c>, and file, URL and the other codes are dropped (an argument that is
        /// only field codes goes with them).
        /// </summary>
        /// <returns>Null when the value is empty, has an unterminated quote or an unknown field code.</returns>
        public static IReadOnlyList<string>? ParseDesktopEntry(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            var text = UnescapeDesktopString(value);
            var words = new List<string>();
            var word = new StringBuilder();
            var inWord = false;
            var quoted = false;
            var onlyFieldCodes = true;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (!inWord)
                {
                    if (char.IsWhiteSpace(c))
                    {
                        continue;
                    }
                    inWord = true;
                    quoted = false;
                    onlyFieldCodes = true;
                    word.Clear();
                }
                if (c == '"')
                {
                    // An argument is quoted in whole; "a"b is read as a then b, as a shell would.
                    if (!quoted && word.Length == 0)
                    {
                        quoted = true;
                        onlyFieldCodes = false;
                        var end = ReadQuoted(text, i + 1, word);
                        if (end < 0)
                        {
                            return null;
                        }
                        i = end;
                        continue;
                    }
                    return null;
                }
                if (char.IsWhiteSpace(c))
                {
                    if (!onlyFieldCodes)
                    {
                        words.Add(word.ToString());
                    }
                    inWord = false;
                    continue;
                }
                if (quoted)
                {
                    // Text right after a closing quote.
                    return null;
                }
                if (c == '%')
                {
                    if (i + 1 >= text.Length)
                    {
                        return null;
                    }
                    var code = text[++i];
                    if (code == '%')
                    {
                        word.Append('%');
                        onlyFieldCodes = false;
                    }
                    else if (FieldCodes.IndexOf(code) < 0)
                    {
                        return null;
                    }
                    continue;
                }
                if (c == '\\' && i + 1 < text.Length)
                {
                    // Reserved outside quotes; read as an escape of the next character, as a shell would.
                    c = text[++i];
                }
                word.Append(c);
                onlyFieldCodes = false;
            }
            if (inWord && !onlyFieldCodes)
            {
                words.Add(word.ToString());
            }
            return words.Count == 0 ? null : words;
        }

        /// <summary>The raw <c>Exec=</c> value of the <c>[Desktop Entry]</c> group of a .desktop file.</summary>
        /// <returns>Null when the group has no <c>Exec</c> key.</returns>
        /// <exception cref="IOException">The file cannot be read.</exception>
        public static string? ReadDesktopEntryExec(string path)
        {
            var inDesktopEntry = false;
            foreach (var raw in File.ReadLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#')
                {
                    continue;
                }
                if (line[0] == '[')
                {
                    inDesktopEntry = line == "[Desktop Entry]";
                    continue;
                }
                var eq = line.IndexOf('=');
                if (inDesktopEntry && eq > 0 && line[..eq].TrimEnd() == "Exec")
                {
                    return line[(eq + 1)..].TrimStart();
                }
            }
            return null;
        }

        /// <summary>Reads a quoted argument from just after its opening quote up to the closing one.</summary>
        /// <returns>The index of the closing quote, -1 when there is none.</returns>
        private static int ReadQuoted(string text, int start, StringBuilder word)
        {
            for (var i = start; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '"')
                {
                    return i;
                }
                if (c == '\\' && i + 1 < text.Length && text[i + 1] is '"' or '`' or '$' or '\\')
                {
                    c = text[++i];
                }
                else if (c == '%' && i + 1 < text.Length && text[i + 1] == '%')
                {
                    // Field codes must not be in a quoted argument, but a % in one is still written %%.
                    i++;
                }
                word.Append(c);
            }
            return -1;
        }

        /// <summary>The string escapes of a .desktop file's values: <c>\s \n \t \r \\</c>.</summary>
        private static string UnescapeDesktopString(string value)
        {
            if (!value.Contains('\\'))
            {
                return value;
            }
            var sb = new StringBuilder(value.Length);
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                if (c == '\\' && i + 1 < value.Length)
                {
                    var next = value[i + 1];
                    var unescaped = next switch
                    {
                        's' => ' ',
                        'n' => '\n',
                        't' => '\t',
                        'r' => '\r',
                        '\\' => '\\',
                        _ => (char?)null,
                    };
                    if (unescaped != null)
                    {
                        sb.Append(unescaped.Value);
                        i++;
                        continue;
                    }
                }
                sb.Append(c);
            }
            return sb.ToString();
        }

        private static string QuoteDesktopArgument(string arg)
        {
            if (arg.Length > 0 && arg.IndexOfAny(DesktopReservedChars.ToCharArray()) < 0)
            {
                return arg;
            }
            var sb = new StringBuilder("\"");
            foreach (var c in arg)
            {
                if (c is '"' or '`' or '$' or '\\')
                {
                    sb.Append('\\');
                }
                sb.Append(c);
            }
            return sb.Append('"').ToString();
        }

        /// <summary>
        /// One word of a systemd command line: as it is when nothing in it is special to systemd's parser, else in
        /// double quotes with C-style escapes. <c>%</c> (every word) and <c>$</c> (arguments) are doubled afterwards.
        /// </summary>
        private static string QuoteSystemdArgument(string arg)
        {
            if (arg.Length > 0 && !arg.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '"' or '\'' or '\\' or ';'))
            {
                return arg;
            }
            var sb = new StringBuilder("\"");
            foreach (var c in arg)
            {
                switch (c)
                {
                    case '"':
                        sb.Append("\\\"");
                        break;
                    case '\\':
                        sb.Append("\\\\");
                        break;
                    case '\n':
                        sb.Append("\\n");
                        break;
                    case '\t':
                        sb.Append("\\t");
                        break;
                    case '\r':
                        sb.Append("\\r");
                        break;
                    default:
                        if (char.IsControl(c))
                        {
                            sb.Append("\\x").Append(((int)c).ToString("x2", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            return sb.Append('"').ToString();
        }
    }
}
