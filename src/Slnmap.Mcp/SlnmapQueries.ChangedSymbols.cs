using Slnmap.Core.Graph;
using Slnmap.Core.Provenance;

namespace Slnmap.Mcp;

/// <summary>From changed lines to the symbols they belong to.</summary>
public sealed partial class SlnmapQueries
{
    /// <param name="Symbols">Every symbol of the graph on a changed line, the removed ones included.</param>
    /// <param name="Removed">The ids of the ones that are not written any more.</param>
    /// <param name="Files">The changed files the graph has, by the path it has them under.</param>
    /// <param name="NotFollowed">The other ones, and those with no symbol on a changed line.</param>
    private sealed record ChangedCode(
        IReadOnlyList<SymbolNode> Symbols, IReadOnlySet<string> Removed, IReadOnlyCollection<string> Files, IReadOnlyList<UnfollowedFile> NotFollowed);

    private async Task<ChangedCode> ChangedSymbolsAsync(IReadOnlyList<GitChanges> repositories, CancellationToken cancellationToken)
    {
        // The graph writes a path as the solution had it: git's differs in the slashes, and on Windows in the case.
        var known = new Dictionary<string, string>(FileComparer);
        foreach (var file in await _store.GetSourceFilesAsync(cancellationToken).ConfigureAwait(false))
        {
            known.TryAdd(file.Path.Replace('\\', '/'), file.Path);
        }

        foreach (var module in await _store.GetNodesByKindAsync(NodeKind.FrontendModule, cancellationToken).ConfigureAwait(false))
        {
            known.TryAdd(module.FilePath!.Replace('\\', '/'), module.FilePath!); // an older graph has no record of them
        }

        var changed = (
            from repository in repositories
            from file in repository.Files
            let path = $"{repository.Root.Replace('\\', '/').TrimEnd('/')}/{file.Path}"
            select (File: file, Path: path, Known: known.GetValueOrDefault(path))).ToList();
        var files = changed.Select(static c => c.Known).OfType<string>().ToList();
        var declared = (await _store.GetNodesInFilesAsync(files, cancellationToken).ConfigureAwait(false))
            .Where(static n => n.Span is not null && IsChangeable(n.Kind))
            .ToLookup(static n => n.FilePath!, StringComparer.Ordinal);

        var symbols = new Dictionary<string, SymbolNode>(StringComparer.Ordinal);
        var removed = new HashSet<string>(StringComparer.Ordinal);
        var notFollowed = new List<UnfollowedFile>();
        var source = new LineResolver();
        foreach (var (file, path, stored) in changed)
        {
            if (stored is null)
            {
                notFollowed.Add(new UnfollowedFile(path, !IsSourceFile(path) ? NotSource : file.Kind == GitChangeKind.Deleted ? DeletedBefore : NotInGraph));
                continue;
            }

            List<SymbolNode> written = [.. declared[stored].Where(static n => n.Span != LiveGraphStore.Gone)];
            List<SymbolNode> gone = [.. declared[stored].Where(static n => n.Span == LiveGraphStore.Gone)];
            if (file.Kind == GitChangeKind.Deleted || source.WholeText(stored) is not { } text)
            {
                gone.AddRange(written);
                written = [];
            }
            else if (_store is LiveGraphStore live && live.Changes.Files.TryGetValue(stored, out var since) && since is { Kind: SourceChangeKind.Edited, Lines: null })
            {
                notFollowed.Add(new UnfollowedFile(path, NoLines));
                continue;
            }
            else if (file.Kind == GitChangeKind.Edited)
            {
                written = [.. new ChangedLineReader(text, written).SymbolsOn(file.Lines)];
            }

            foreach (var symbol in written.Concat(gone))
            {
                symbols[symbol.Id] = symbol;
            }

            removed.UnionWith(gone.Select(static n => n.Id));
            if (written.Count + gone.Count == 0)
            {
                notFollowed.Add(new UnfollowedFile(path, OutsideSymbols));
            }
        }

        return new ChangedCode([.. symbols.Values], removed, files, notFollowed);
    }

    /// <summary>A call site is left out: it is the function around it that changed.</summary>
    private static bool IsChangeable(NodeKind kind) =>
        kind == NodeKind.Endpoint || (RankOf(kind) < int.MaxValue && kind is not (NodeKind.Namespace or NodeKind.Project or NodeKind.FrontendModule));

    private static bool IsSourceFile(string path) =>
        Path.GetExtension(path).ToUpperInvariant() is ".CS" or ".TS" or ".TSX" or ".JS" or ".JSX" or ".MTS" or ".CTS" or ".MJS" or ".CJS";

    /// <summary>The symbols of one file, by line.</summary>
    private sealed class ChangedLineReader
    {
        private readonly string _text;
        private readonly List<int> _starts = [0];
        private readonly List<(SymbolNode Node, int Start, int End)> _declared; // offsets, the longest first
        private readonly ILookup<int, SymbolNode> _namedOn;
        private readonly Dictionary<int, SymbolNode> _headers = [];
        private readonly HashSet<int> _insideAttribute = []; // the lines whose attribute starts further up
        private readonly HashSet<int> _comments;

        public ChangedLineReader(string text, IReadOnlyList<SymbolNode> declared)
        {
            _text = text;
            for (int i = text.IndexOf('\n', StringComparison.Ordinal); i >= 0; i = text.IndexOf('\n', i + 1))
            {
                _starts.Add(i + 1);
            }

            _comments = CommentLines([.. Enumerable.Range(0, _starts.Count).Select(TextOf)]);

            // What is chained to a registration (".RequireAuthorization()") belongs to the endpoint, to the end of the statement.
            _declared = [.. declared
                .Select(n => (Node: n, n.Span!.Value.Start, End: n.Kind == NodeKind.Endpoint && text.IndexOf(';', Math.Min(n.Span.Value.End, text.Length)) is >= 0 and var end ? end : n.Span.Value.End))
                .OrderByDescending(static d => d.End - d.Start)];
            _namedOn = _declared.ToLookup(d => LineAt(d.Start), static d => d.Node);

            // Lines inside a member are never the header of the next one, however they end.
            var members = new HashSet<int>();
            foreach (var (_, start, end) in _declared.Where(d => !_declared.Any(o => o.Start > d.Start && o.End <= d.End)))
            {
                members.UnionWith(Enumerable.Range(LineAt(start), LineAt(end) - LineAt(start) + 1));
            }

            foreach (var named in _namedOn)
            {
                // Upwards, so an attribute over several lines is met at its "]" and is open until its "[".
                int open = 0;
                for (int line = named.Key - 1; line >= 0 && !members.Contains(line) && _namedOn[line].FirstOrDefault() is null; line--)
                {
                    bool comment = _comments.Contains(line);
                    if (open == 0 && !comment && !IsHeader(TextOf(line), named.First().Kind))
                    {
                        break;
                    }

                    _headers.TryAdd(line, named.First());
                    open = comment ? open : Math.Max(0, open + OpenedUpwards(TextOf(line)));
                    if (open > 0)
                    {
                        _insideAttribute.Add(line);
                    }
                }
            }
        }

        public IEnumerable<SymbolNode> SymbolsOn(IEnumerable<GitChangedLines> ranges) =>
            ranges.SelectMany(range =>
            {
                List<int> code = [.. Enumerable.Range(range.First - 1, range.Count).Where(IsCode)];
                return code.Count > 0 ? code.SelectMany(On) : Around(range); // code that made way for a comment was removed
            }).DistinctBy(static n => n.Id, StringComparer.Ordinal);

        /// <summary>What is declared on a line, or whose attributes and comments it is one of; without either, what it is inside of.</summary>
        private IEnumerable<SymbolNode> On(int line) =>
            _namedOn[line].Any() ? _namedOn[line]
                : _headers.TryGetValue(line, out var header) ? [header]
                : Inside(_starts[line] + TextOf(line).Length - TextOf(line).TrimStart().Length);

        private bool IsCode(int line) => line < _starts.Count && !_comments.Contains(line) && SaysSomething(TextOf(line));

        /// <summary>
        /// Where something was removed. A whole member, and it is the type around it that changed; an attribute, and it is what follows.
        /// </summary>
        private IEnumerable<SymbolNode> Around(GitChangedLines range)
        {
            var comments = CommentLines(range.Removed);
            if (!range.Removed.Where((l, i) => !comments.Contains(i) && SaysSomething(l)).Any())
            {
                return [];
            }

            int next = range.Count == 0 ? range.First : range.First - 1 + range.Count; // 0-based, the line after the change
            if (next < _starts.Count && (_namedOn[next].FirstOrDefault() ?? _headers.GetValueOrDefault(next)) is { } follows
                && (_insideAttribute.Contains(next) || IsHeader(range.Removed.Last(static l => !string.IsNullOrWhiteSpace(l)), follows.Kind)))
            {
                return [follows];
            }

            return Inside(next < _starts.Count ? _starts[next] : _text.Length);
        }

        private IEnumerable<SymbolNode> Inside(int offset) =>
            _declared.LastOrDefault(d => d.Start < offset && d.End > offset).Node is { } innermost ? [innermost] : [];

        /// <summary>In the frontend only a decorator: there a statement needs no semicolon, so its end does not show.</summary>
        private static bool IsHeader(string line, NodeKind of) =>
            line.Trim() is { Length: > 0 } text && (IsFrontendKind(of) ? text[0] == '@' : text[^1] is not (';' or '{' or '}' or ','));

        /// <summary>How many "]" of a line have their "[" further up; what is in quotes does not count.</summary>
        private static int OpenedUpwards(string line)
        {
            int open = 0;
            bool quoted = false;
            for (int i = 0; i < line.Length; i++)
            {
                quoted ^= line[i] == '"' && (i == 0 || line[i - 1] != '\\');
                open += quoted ? 0 : line[i] switch { ']' => 1, '[' => -1, _ => 0 };
            }

            return open;
        }

        /// <summary>A blank line and a brace on its own change nothing.</summary>
        private static bool SaysSomething(string line) => line.Any(char.IsLetterOrDigit);

        /// <summary>The lines that are nothing but a comment. One whose start is not among the lines is not recognised, and counts as code.</summary>
        private static HashSet<int> CommentLines(IReadOnlyList<string> lines)
        {
            var comments = new HashSet<int>();
            for (int i = 0; i < lines.Count; i++)
            {
                string line = lines[i].Trim();
                if (line.StartsWith("//", StringComparison.Ordinal))
                {
                    comments.Add(i);
                }
                else if (line.StartsWith("/*", StringComparison.Ordinal))
                {
                    int end = i;
                    while (end < lines.Count && !lines[end].Contains("*/", StringComparison.Ordinal))
                    {
                        end++;
                    }

                    // Code can follow the end of a comment on its line; one that never ends is no comment.
                    if (end < lines.Count)
                    {
                        comments.UnionWith(Enumerable.Range(i, end - i + (lines[end].TrimEnd().EndsWith("*/", StringComparison.Ordinal) ? 1 : 0)));
                        i = end;
                    }
                }
            }

            return comments;
        }

        private string TextOf(int line) =>
            _text[_starts[line]..(line + 1 < _starts.Count ? _starts[line + 1] - 1 : _text.Length)].TrimEnd('\r');

        private int LineAt(int offset)
        {
            int at = _starts.BinarySearch(offset);
            return at >= 0 ? at : ~at - 1;
        }
    }
}
