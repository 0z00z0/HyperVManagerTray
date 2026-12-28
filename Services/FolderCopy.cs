namespace HyperVManagerTray.Services;

/// <summary>Copies large files with progress and cancel. Never overwrites a file.</summary>
public static class FolderCopy
{
    /// <summary>Copies everything in <paramref name="source"/> into <paramref name="target"/>.</summary>
    public static void Copy(string source, string target, IProgress<int> progress, CancellationToken ct) =>
        CopyFiles([.. Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
            .Select(f => (f, Path.Combine(target, Path.GetRelativePath(source, f))))], progress, ct);

    public static void CopyFiles(IReadOnlyList<(string From, string To)> files, IProgress<int> progress, CancellationToken ct)
    {
        long total = Math.Max(1, files.Sum(f => new FileInfo(f.From).Length)), done = 0;
        int  shown = -1;
        var  buffer = new byte[4 * 1024 * 1024];
        foreach (var (from, to) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            using var input  = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
            using var output = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1);
            int read;
            while ((read = input.Read(buffer)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                output.Write(buffer, 0, read);
                done += read;
                int percent = (int)(done * 100 / total);
                if (percent != shown) progress.Report(shown = percent);
            }
        }
        ct.ThrowIfCancellationRequested();
    }
}
