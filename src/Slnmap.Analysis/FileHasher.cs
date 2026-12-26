using System.Collections.Concurrent;
using Slnmap.Core.Freshness;
using Slnmap.Core.Storage;

namespace Slnmap.Analysis;

internal static class FileHasher
{
    /// <summary>
    /// The hash and the line fingerprints of each file as it is on disk. Unreadable files are omitted,
    /// which also excludes them from analysis for this run.
    /// </summary>
    public static IReadOnlyDictionary<string, FileRecord> ReadFiles(IEnumerable<string> paths, CancellationToken cancellationToken)
    {
        var records = new ConcurrentDictionary<string, FileRecord>(StringComparer.Ordinal);
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Environment.ProcessorCount,
            CancellationToken = cancellationToken,
        };

        Parallel.ForEach(paths, options, path =>
        {
            if (SourceFile.Read(path) is { } record)
            {
                records[path] = record;
            }
        });

        return records;
    }
}
