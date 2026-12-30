namespace HyperVManagerTray.Helpers;

/// <summary>The lines of an (i) text, made short enough that none is cut off.</summary>
internal static class InfoText
{
    public const int LineWidth = 80;

    /// <summary>Breaks a line longer than <paramref name="width"/> at a space; a bullet's next line is indented under its text.</summary>
    public static string Fit(string text, int width = LineWidth)
    {
        var lines = new List<string>();
        foreach (var line in text.Split('\n'))
        {
            var indent = line.StartsWith("• ", StringComparison.Ordinal) ? "  " : "";
            var rest = line;
            while (rest.Length > width)
            {
                var cut = rest.LastIndexOf(' ', width);
                if (cut <= indent.Length) break;
                lines.Add(rest[..cut]);
                rest = indent + rest[(cut + 1)..];
            }
            lines.Add(rest);
        }
        return string.Join('\n', lines);
    }
}
