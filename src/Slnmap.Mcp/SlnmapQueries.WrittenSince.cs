using System.Globalization;
using System.Text;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

public sealed partial class SlnmapQueries
{
    /// <summary>A name more types than this declare a member of says too little about which one a line means.</summary>
    private const int OwnersOfATellingName = 3;

    private const int WrittenLinesShown = 10;

    /// <summary>What a walk found in the lines written since the graph was built.</summary>
    private sealed class WrittenPath
    {
        public List<(WrittenLine Line, string Name)> Lines { get; } = [];

        public HashSet<string> CommonNames { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Looked { get; } = new(StringComparer.Ordinal);

        public bool TooMany { get; set; }
    }

    /// <summary>
    /// Goes on from what is impacted through the lines the graph does not have yet: a changed line that names
    /// an impacted member makes the member it is in impacted, and everything that depends on that one. A new
    /// member has no dependents in the graph, so the changed lines that name it are followed instead.
    /// </summary>
    private async Task FollowWrittenLinesAsync(
        IReadOnlyCollection<SymbolNode> asked, IEnumerable<SymbolNode> seeds, Dictionary<string, ReachableNode> impacted, HashSet<string> changing,
        int maxDepth, WrittenPath path, CancellationToken cancellationToken)
    {
        if (_store is not LiveGraphStore { Changes.Files.Count: > 0 } live
            || await live.LinesWrittenSinceAsync(cancellationToken).ConfigureAwait(false) is not { Count: > 0 } written)
        {
            return;
        }

        if (written.Count > LinesWrittenSince.Cap)
        {
            path.TooMany = true;
            return;
        }

        var naming = written.SelectMany(static l => l.Names.Select(name => (Name: name, Line: l))).ToLookup(static x => x.Name, static x => x.Line, StringComparer.Ordinal);
        var askedNames = asked.Select(LiveGraphStore.WrittenName).ToHashSet(StringComparer.Ordinal);
        var wave = NamesOf(seeds.Select(static n => new ReachableNode(n, 0)).Concat(impacted.Values));
        while (wave.Count > 0 && impacted.Count <= IndirectExpansionCap)
        {
            var common = await CommonNamesAsync(wave.Keys, cancellationToken).ConfigureAwait(false);
            path.CommonNames.UnionWith(common.Where(n => !askedNames.Contains(n)));
            var newMembers = new Dictionary<string, int>(StringComparer.Ordinal);
            var entered = new List<ReachableNode>();
            foreach (var (name, depth) in wave.Where(n => !common.Contains(n.Key) || askedNames.Contains(n.Key)).OrderBy(static n => n.Value))
            {
                bool isCommon = common.Contains(name);
                foreach (var line in naming[name])
                {
                    // "Id" is a member of everything: only in a file that also names the type asked about.
                    if (isCommon && !asked.Any(a => line.FileNames.Contains(OwnerName(a))))
                    {
                        continue;
                    }

                    if (line.Inside is null)
                    {
                        path.Lines.Add((line, name));
                        if (line.NewMember is { } member && depth + 1 < maxDepth && path.Looked.Add(member))
                        {
                            newMembers[member] = depth + 1;
                        }
                    }
                    else if (!changing.Contains(line.Inside.Id) && impacted.TryAdd(line.Inside.Id, new ReachableNode(line.Inside, depth + 1)))
                    {
                        path.Lines.Add((line, name));
                        entered.Add(impacted[line.Inside.Id]);
                    }
                }
            }

            // One walk for all that were entered at the same depth.
            var reachedNow = new List<ReachableNode>(entered);
            foreach (var sameDepth in entered.Where(r => r.Depth < maxDepth).GroupBy(static r => r.Depth).OrderBy(static g => g.Key))
            {
                var walked = await _store.TraverseAsync([.. sameDepth.Select(static r => r.Node.Id)], EdgeDirection.Incoming, maxDepth - sameDepth.Key, ImpactTraversalCap, cancellationToken).ConfigureAwait(false);
                foreach (var reached in walked.Where(r => !changing.Contains(r.Node.Id)))
                {
                    var here = reached with { Depth = sameDepth.Key + reached.Depth };
                    if (impacted.TryAdd(reached.Node.Id, here))
                    {
                        reachedNow.Add(here);
                    }
                }
            }

            wave = NamesOf(reachedNow);
            foreach (var (member, depth) in newMembers)
            {
                wave[member] = depth;
            }
        }

        // The names not looked at yet that a changed line has, with the depth of the nearest symbol of that name.
        Dictionary<string, int> NamesOf(IEnumerable<ReachableNode> nodes)
        {
            var names = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (node, depth) in nodes.Where(r => r.Depth < maxDepth).OrderBy(static r => r.Depth))
            {
                if (LiveGraphStore.WrittenName(node) is { } name && naming.Contains(name) && path.Looked.Add(name))
                {
                    names[name] = depth;
                }
            }

            return names;
        }
    }

    /// <summary>The bare name of the type that declares a member.</summary>
    private static string OwnerName(SymbolNode member)
    {
        string owner = OwnerOf(member);
        return owner[(owner.LastIndexOf('.') + 1)..].Split('<')[0];
    }

    /// <summary>The names that members of many types have, so that a line with one of them does not say which is meant.</summary>
    private async Task<HashSet<string>> CommonNamesAsync(IReadOnlyCollection<string> names, CancellationToken cancellationToken)
    {
        var common = new HashSet<string>(StringComparer.Ordinal);
        foreach (string name in names)
        {
            if ((await _store.GetNodesByNameAsync(name, cancellationToken).ConfigureAwait(false))
                .Select(static n => n.FilePath is not null && IsFrontendKind(n.Kind) ? n.FilePath : OwnerOf(n))
                .Distinct(StringComparer.Ordinal).Skip(OwnersOfATellingName).Any())
            {
                common.Add(name);
            }
        }

        return common;
    }

    private static void AppendWrittenPath(StringBuilder builder, WrittenPath path)
    {
        if (path.TooMany)
        {
            builder.AppendLine($"More than {LinesWrittenSince.Cap} lines changed after the graph was built, so calls in them are not followed: what is listed is the code as it was then.");
        }

        if (path.Lines.Count > 0)
        {
            builder.AppendLine($"Goes on through {path.Lines.Count} line(s) written after the graph was built, matched by name and not compiled:");
            foreach (var (line, name) in path.Lines.Take(WrittenLinesShown))
            {
                string inside = line.Inside is { } member ? ShortName(member) : line.NewMember is { } added ? $"{added} (new)" : "(new)";
                string code = line.Code.Length <= CodeWidth ? line.Code : line.Code[..CodeWidth] + "...";
                builder.AppendLine($"  {line.File}:{line.Number.ToString(CultureInfo.InvariantCulture)} {inside}{CodeSeparator}{code}  (names {name})");
            }

            if (path.Lines.Count > WrittenLinesShown)
            {
                builder.AppendLine($"  ...and {path.Lines.Count - WrittenLinesShown} more.");
            }
        }

        if (path.CommonNames.Count > 0)
        {
            builder.AppendLine($"Not followed in the changed lines, because more than {OwnersOfATellingName} types have a member of that name: {string.Join(", ", path.CommonNames.Order(StringComparer.Ordinal).Take(8))}.");
        }
    }
}
