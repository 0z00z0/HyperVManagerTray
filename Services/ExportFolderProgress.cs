using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.Services;

/// <summary>Turns the one percentage of a Hyper-V export into progress per disk, by reading the sizes of the files
/// in the export folder each time the percentage is reported. Never opens a file.</summary>
internal sealed class ExportFolderProgress(IReadOnlyList<VmFile> source, string folder, IProgress<ExportProgress> progress)
    : IProgress<int>, IDisposable
{
    private readonly IReadOnlyList<VmFile> _files = ExportProgressRules.Followed(source);
    private readonly List<int> _appeared = [];
    private Task<long?[]?>? _reading;
    private long?[]? _found;
    private int      _readAt;
    private bool     _sizesMislead;

    /// <summary>Returns at once: a share that does not answer must not hold back a cancel.</summary>
    public void Report(int percent)
    {
        if (_files.Count > 0 && _reading is null or { IsCompleted: true })
        {
            if (_reading?.Result is { } found) Take(found);
            _readAt  = percent;
            _reading = Task.Run(ReadSizes);
        }
        progress.Report(_found is not null && !_sizesMislead
            ? ExportProgressRules.FromSizes(_files, _found) : ExportProgressRules.FromPercent(_files, _appeared, percent));
    }

    private void Take(long?[] found)
    {
        _found = found;
        _appeared.AddRange(Enumerable.Range(0, found.Length).Where(i => found[i] is not null && !_appeared.Contains(i)));
        // Once wrong, always wrong: near the end the two agree again without the sizes being any truer.
        _sizesMislead |= !ExportProgressRules.Agrees(_files, found, _readAt);
    }

    /// <returns>The size of each file found, or null when the folder cannot be read.</returns>
    private long?[]? ReadSizes()
    {
        try
        {
            var byName = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .GroupBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => new Queue<string>(g.Order(StringComparer.OrdinalIgnoreCase)), StringComparer.OrdinalIgnoreCase);
            // A directory listing holds the old size of a file being written, so each file is asked for itself.
            return [.. _files.Select(f => byName.TryGetValue(Path.GetFileName(f.Path), out var paths) && paths.TryDequeue(out var path)
                ? new FileInfo(path).Length : (long?)null)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Waits briefly for a read under way, which could keep an unfinished folder from being deleted.</summary>
    public void Dispose() => _reading?.Wait(TimeSpan.FromSeconds(5));
}
