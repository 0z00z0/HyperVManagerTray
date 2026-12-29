namespace HyperVManagerTray.Services;

/// <summary>Copies large files with progress and cancel. Never overwrites a file.</summary>
public static class FolderCopy
{
    private const int ReportEvery = 250;   // milliseconds

    /// <summary>Copies everything in <paramref name="source"/> into <paramref name="target"/>.</summary>
    /// <param name="except">Paths of files in <paramref name="source"/> to leave out.</param>
    public static void Copy(string source, string target, IReadOnlyList<string> except, IProgress<int> progress, CancellationToken ct)
    {
        List<(string From, string To)> files = [.. Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
            .Except(except, StringComparer.OrdinalIgnoreCase)
            .Select(f => (f, Path.Combine(target, Path.GetRelativePath(source, f))))];
        long total = Math.Max(1, files.Sum(f => new FileInfo(f.From).Length));
        CopyFiles(files, copied => progress.Report((int)(copied.Sum() * 100 / total)), ct);
    }

    /// <param name="report">Called now and then, and after each file, with the bytes copied of every file.</param>
    public static void CopyFiles(IReadOnlyList<(string From, string To)> files, Action<IReadOnlyList<long>> report, CancellationToken ct)
    {
        var  copied   = new long[files.Count];
        var  buffer   = new byte[4 * 1024 * 1024];
        long reported = Environment.TickCount64;
        report(copied);
        for (int i = 0; i < files.Count; i++)
        {
            var (from, to) = files[i];
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            using (var input  = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan))
            using (var output = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1))
            {
                int read;
                while ((read = input.Read(buffer)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read);
                    copied[i] += read;
                    if (Environment.TickCount64 - reported < ReportEvery) continue;
                    reported = Environment.TickCount64;
                    report(copied);
                }
            }
            report(copied);
        }
        ct.ThrowIfCancellationRequested();
    }
}
