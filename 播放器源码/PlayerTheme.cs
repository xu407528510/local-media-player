using System.Windows;
using System.Windows.Media;

namespace LocalMusic
{
    internal static class PlayerTheme
    {
        // Each row supplies the same role in the dark and light palettes.
        private static readonly string[,] Colors =
        {
            { "Canvas",           "#151416", "#FDFDFA" },
            { "CanvasBase",       "#151416", "#FDFDFA" },
            { "Stage",            "#1A171A", "#F2F6F3" },
            { "Panel",            "#1D1B1E", "#EFF2F2" },
            { "Chrome",           "#19181B", "#F3F4F6" },
            { "Transport",        "#201E21", "#F5F6F7" },
            { "Text",             "#F5F2F4", "#1C221E" },
            { "Muted",            "#C1B7BE", "#53625A" },
            { "Quiet",            "#A79DA5", "#646F68" },
            { "Elevated",         "#272327", "#EDF1EF" },
            { "Hover",            "#332B31", "#E6EEEA" },
            { "Line",             "#3A3239", "#D7DEDA" },
            { "SearchSurface",    "#222024", "#FFFFFF" },
            { "ScrollThumb",      "#5D515A", "#ACBAB3" },
            { "Accent",           "#D92D4D", "#147F59" },
            { "AccentHover",      "#C72846", "#106846" },
            { "OnAccent",         "#FFFFFF", "#FFFFFF" },
            { "AccentText",       "#FF889C", "#126C4C" },
            { "AccentTint",       "#40232D", "#D9EEE4" },
            { "AccentTintHover",  "#502834", "#CBE7DA" },
            { "Focus",            "#F78CA0", "#377D62" },
            { "SingleTile",       "#39242C", "#DEEEE5" },
            { "SingleGlyph",      "#F37A90", "#147453" },
            { "CollectionTile",   "#382735", "#E4EFEB" },
            { "CollectionGlyph",  "#DD9DBD", "#3C755F" },
            { "RecordLabel",      "#C82B49", "#178560" },
            { "RecordInner",      "#392831", "#293A33" },
            { "RecordEdge",       "#171518", "#171C19" },
            { "RecordGroove",     "#57454F", "#4B5D52" },
            { "SpectrumLow",      "#FF8095", "#14875C" },
            { "SpectrumHigh",     "#D99ABF", "#499C82" }
        };

        public static void Apply(ResourceDictionary resources, bool light, bool withBackdrop = false)
        {
            int column = light ? 2 : 1;
            for (int row = 0; row < Colors.GetLength(0); row++)
            {
                string key = Colors[row, 0];
                Color color = (Color)ColorConverter.ConvertFromString(Colors[row, column]);
                if (withBackdrop)
                    color.A = BackdropAlpha(key, light);
                var brush = new SolidColorBrush(color);
                brush.Freeze();
                resources[key] = brush;
            }
        }

        private static byte BackdropAlpha(string key, bool light)
        {
            switch (key)
            {
                case "Canvas": return light ? (byte)208 : (byte)196;
                case "Stage": return 45;
                case "Panel": return 83;
                case "Chrome": return 141;
                case "Transport": return 132;
                default: return 255;
            }
        }
    }
}
