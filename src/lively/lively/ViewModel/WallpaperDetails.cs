using System.ComponentModel;
using System.Reflection;
using lively.Common;
using lively.Models;

namespace lively
{
    /// <summary>What the library's About flyout shows of a wallpaper, from its LivelyInfo.json; "—" for a missing field.</summary>
    public sealed class WallpaperDetails
    {
        private const string Missing = "—";

        private WallpaperDetails(string title, string author, string description, string license, string contact, string type, string folder)
        {
            Title = title;
            Author = author;
            Description = description;
            License = license;
            Contact = contact;
            Type = type;
            Folder = folder;
        }

        public string Title { get; }

        public string Author { get; }

        public string Description { get; }

        public string License { get; }

        public string Contact { get; }

        /// <summary>The type's description and its name, for example "Webpage (web)".</summary>
        public string Type { get; }

        public string Folder { get; }

        public static WallpaperDetails From(LibraryModel item)
        {
            var info = item.LivelyInfo;
            return new WallpaperDetails(
                OrMissing(info.Title),
                OrMissing(info.Author),
                OrMissing(info.Desc),
                OrMissing(info.License),
                OrMissing(info.Contact),
                DescribeType(info.Type),
                item.LivelyInfoFolderPath);
        }

        private static string DescribeType(WallpaperType type)
        {
            var name = type.ToString();
            var description = typeof(WallpaperType).GetField(name)?.GetCustomAttribute<DescriptionAttribute>()?.Description;
            return description == null ? name : $"{description} ({name})";
        }

        private static string OrMissing(string? value) => string.IsNullOrWhiteSpace(value) ? Missing : value.Trim();
    }
}
