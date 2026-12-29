namespace HyperVManagerTray.Services;

/// <summary>Removes the empty folders a move leaves behind.</summary>
public static class EmptyFolders
{
    /// <summary>Deletes every empty folder in <paramref name="folder"/>, which itself is kept. A link is never
    /// followed or deleted, and a folder that cannot be read or deleted is left.</summary>
    public static void DeleteIn(string folder)
    {
        try
        {
            foreach (var child in new DirectoryInfo(folder).GetDirectories())
            {
                if (child.LinkTarget is not null || child.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                DeleteIn(child.FullName);
                // Not recursive, so Windows itself refuses a folder that holds anything.
                try { child.Delete(recursive: false); } catch (Exception ex) when (IsExpected(ex)) { }
            }
        }
        catch (Exception ex) when (IsExpected(ex)) { }
    }

    /// <summary>Whether <paramref name="folder"/> holds a file at any depth. One that cannot be read counts as such.</summary>
    public static bool HasFiles(string folder)
    {
        if (File.Exists(folder)) return true;
        if (!Directory.Exists(folder)) return false;
        try { return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any(); }
        catch (Exception ex) when (IsExpected(ex)) { return true; }
    }

    private static bool IsExpected(Exception ex) => ex is IOException or UnauthorizedAccessException;
}
