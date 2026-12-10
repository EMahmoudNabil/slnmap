using System.Globalization;
using System.Text;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

public sealed partial class SlnmapQueries
{
    private const int TestsCap = 60;
    private const int TestsMaxHops = 5;

    /// <summary>
    /// The class names (without the <c>Attribute</c> suffix) that mark a test method: xUnit
    /// <c>[Fact]</c>/<c>[Theory]</c>, NUnit <c>[Test]</c>/<c>[TestCase]</c>/<c>[TestCaseSource]</c>
    /// (and its <c>[Theory]</c>), MSTest <c>[TestMethod]</c>/<c>[DataTestMethod]</c>. Matched by
    /// class name in any namespace, so another framework or a version that moves them still counts.
    /// </summary>
    private static readonly HashSet<string> TestAttributeNames = new(StringComparer.Ordinal)
    {
        "Fact", "Theory", "Test", "TestCase", "TestCaseSource", "TestMethod", "DataTestMethod",
    };

    /// <summary>
    /// Name endings of the usual extensions of those attributes — <c>[SkippableFact]</c>,
    /// <c>[RetryTheory]</c>, <c>[UITestMethod]</c> — which derive from them and mark tests too.
    /// </summary>
    private static readonly string[] TestAttributeSuffixes = ["Fact", "Theory", "TestMethod"];

    public Task<string> FindTestsForSymbolAsync(string fqn, CancellationToken cancellationToken = default) =>
        FindTestsForSymbolAsync(fqn, offset: 0, cancellationToken);

    /// <summary>
    /// Finds the tests that transitively reach a symbol, nearest first. A test is a method carrying
    /// a test attribute (<see cref="TestAttributeNames"/>), in any project; helpers, test-class
    /// constructors and other members a test reaches the symbol through are not results — they are
    /// shown as the "via" path. On a type, its members are walked from too, so a test calling a
    /// member — or reading a field/property of the type — reaches it. A graph that records no
    /// test attribute at all (built before schema v2, or a framework not recognised) falls back to
    /// the old heuristic: every member of a project whose name contains "Test", said in the output.
    /// </summary>
    /// <param name="offset">
    /// Where in the full, nearest-first list this page starts; <see cref="TestsCap"/> per call and
    /// the output names the offset of the next page. Ordered by hops, then FQN, then id, so pages
    /// never overlap or skip.
    /// </param>
    public async Task<string> FindTestsForSymbolAsync(string fqn, int offset, CancellationToken cancellationToken = default)
    {
        if (await NotAnalyzedAsync(cancellationToken).ConfigureAwait(false) is { } notReady)
        {
            return notReady;
        }

        offset = Math.Max(offset, 0);

        var matches = await _store.GetNodesByFqnAsync(fqn, cancellationToken).ConfigureAwait(false);
        if (matches.Count == 0)
        {
            return await NotFoundAsync(fqn, cancellationToken).ConfigureAwait(false);
        }

        var projectNodes = await _store.GetNodesByKindAsync(NodeKind.Project, cancellationToken).ConfigureAwait(false);
        var attributor = ProjectAttributor.From(projectNodes);
        var testMethodIds = await TestMethodIdsAsync(cancellationToken).ConfigureAwait(false);
        bool byAttribute = testMethodIds.Count > 0;
        HashSet<string> testProjects = [];
        if (!byAttribute)
        {
            testProjects = projectNodes
                .Select(p => p.Name)
                .Where(n => n.Contains("Test", StringComparison.OrdinalIgnoreCase))
                .ToHashSet(StringComparer.Ordinal);
            if (testProjects.Count == 0)
            {
                return "No test projects detected (no test attributes in the graph, and no project name contains \"Test\"). "
                    + $"Projects in solution: {string.Join(", ", projectNodes.Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal))}.";
            }
        }

        // Seeds: the symbol(s), plus — for a type — its members, so "calls a member of the type"
        // reaches the type as well. One recursive walk over all of them, not one per seed.
        var seeds = matches.ToDictionary(static m => m.Id, static m => m, StringComparer.Ordinal);
        foreach (var target in matches.Where(static m => m.Kind is NodeKind.Class or NodeKind.Interface or NodeKind.Struct or NodeKind.Record))
        {
            var memberEdges = await _store.GetEdgesAsync(target.Id, EdgeDirection.Outgoing, RelationshipKind.Contains, cancellationToken).ConfigureAwait(false);
            foreach (var member in await _store.GetNodesByIdsAsync(memberEdges.Select(static e => e.TargetId), cancellationToken).ConfigureAwait(false))
            {
                if (member.Kind is NodeKind.Method or NodeKind.Constructor or NodeKind.Property or NodeKind.Field or NodeKind.Event)
                {
                    seeds.TryAdd(member.Id, member);
                }
            }
        }

        var reachedList = await _store.TraverseAsync(seeds.Keys.ToList(), EdgeDirection.Incoming, TestsMaxHops, ImpactTraversalCap, cancellationToken).ConfigureAwait(false);
        bool saturated = reachedList.Count >= ImpactTraversalCap;
        var reached = reachedList.ToDictionary(static r => r.Node.Id, StringComparer.Ordinal);

        var tests = reachedList
            .Where(r => byAttribute
                ? r.Node.Kind == NodeKind.Method && testMethodIds.Contains(r.Node.Id)
                : r.Node.Kind is NodeKind.Method or NodeKind.Constructor or NodeKind.Property
                    && attributor.ProjectOf(r.Node.FilePath) is { } project && testProjects.Contains(project))
            .OrderBy(static r => r.Depth)
            .ThenBy(static r => r.Node.Fqn, StringComparer.Ordinal)
            .ThenBy(static r => r.Node.Id, StringComparer.Ordinal)
            .ToList();

        string label = matches.Count == 1 ? $"{matches[0].Kind} {matches[0].Fqn}" : $"symbols named {fqn}";
        string detection = byAttribute
            ? $"(a test is a method marked [Fact], [Theory], [Test], [TestCase], [TestCaseSource], [TestMethod] or [DataTestMethod]; callers followed up to {TestsMaxHops} hops"
                + (seeds.Count > matches.Count ? " from the type and its members" : string.Empty)
                + "; helpers on the way are shown as \"via\", not as results)"
            : $"(heuristic: the graph records no test attributes, so every member of a project whose name contains \"Test\" counts; callers followed up to {TestsMaxHops} hops)";
        if (tests.Count == 0)
        {
            return $"No tests found that reach {label} "
                + "(a test may still exercise it via reflection or integration without a static call).\n"
                + detection
                + (saturated ? $"\n{SaturatedNote()}" : string.Empty);
        }

        string noun = byAttribute ? "test(s)" : "test member(s)";
        int distinctProjects = tests.Select(r => attributor.ProjectOf(r.Node.FilePath)).Distinct(StringComparer.Ordinal).Count();
        var page = tests.Skip(offset).Take(TestsCap).ToList();
        bool paged = offset > 0 || tests.Count > TestsCap;
        string pageNote = paged && page.Count > 0
            ? $" (showing {offset + 1}-{offset + page.Count} of {tests.Count})"
            : string.Empty;

        var builder = new StringBuilder();
        builder.AppendLine($"Tests exercising {label}: {tests.Count} {noun} across {distinctProjects} test project(s), nearest first{pageNote}:");
        builder.AppendLine("By distance: " + string.Join(", ", tests
            .GroupBy(static r => r.Depth)
            .OrderBy(static g => g.Key)
            .Select(static g => $"{HopsLabel(g.Key)} {g.Count()}")));
        builder.AppendLine(detection);
        if (saturated)
        {
            builder.AppendLine(SaturatedNote());
        }

        if (page.Count == 0)
        {
            int lastPageStart = (tests.Count - 1) / TestsCap * TestsCap;
            builder.AppendLine($"  offset {offset} is past the end: {tests.Count} test(s) in total; the last page starts at offset {lastPageStart}.");
        }

        var resolver = new LineResolver();
        foreach (var test in page)
        {
            string via = await ViaPathAsync(test, reached, seeds, matches, cancellationToken).ConfigureAwait(false);
            builder.AppendLine($"  [{HopsLabel(test.Depth)}] {test.Node.Fqn}{LocationSuffix(test.Node, resolver)}{via}");
        }

        int remaining = tests.Count - offset - page.Count;
        if (page.Count > 0 && remaining > 0)
        {
            builder.AppendLine($"  ...{remaining} more; pass offset={offset + page.Count} for the next page.");
        }

        return builder.ToString().TrimEnd();
    }

    private static string HopsLabel(int hops) => hops == 1 ? "1 hop" : $"{hops.ToString(CultureInfo.InvariantCulture)} hops";

    private static string SaturatedNote() =>
        $"note: the walk stopped at {ImpactTraversalCap.ToString("N0", CultureInfo.InvariantCulture)} dependents (nearest first); tests farther away may be missing.";

    /// <summary>
    /// Every method carrying a test attribute, read from the recorded attribute usages (one query
    /// per distinct test attribute, not per method). Empty when the graph has none.
    /// </summary>
    private async Task<HashSet<string>> TestMethodIdsAsync(CancellationToken cancellationToken)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (attributeFqn, _) in await _store.GetAttributeSummaryAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!IsTestAttribute(attributeFqn))
            {
                continue;
            }

            foreach (var usage in await _store.GetAttributeUsagesAsync(attributeFqn, cancellationToken).ConfigureAwait(false))
            {
                ids.Add(usage.TargetId);
            }
        }

        return ids;
    }

    /// <summary>
    /// Whether an attribute FQN (or <c>unresolved:Name</c>, for a project that isn't restored)
    /// names a test attribute — by class name, with or without the <c>Attribute</c> suffix.
    /// </summary>
    internal static bool IsTestAttribute(string attributeFqn)
    {
        const string Unresolved = "unresolved:";
        const string Suffix = "Attribute";
        string name = attributeFqn.StartsWith(Unresolved, StringComparison.Ordinal)
            ? attributeFqn[Unresolved.Length..]
            : attributeFqn;
        int genericStart = name.IndexOf('<', StringComparison.Ordinal);
        if (genericStart >= 0)
        {
            name = name[..genericStart];
        }

        name = name[(name.LastIndexOf('.') + 1)..];
        if (name.Length > Suffix.Length && name.EndsWith(Suffix, StringComparison.Ordinal))
        {
            name = name[..^Suffix.Length];
        }

        return TestAttributeNames.Contains(name)
            || TestAttributeSuffixes.Any(suffix => name.EndsWith(suffix, StringComparison.Ordinal));
    }

    /// <summary>
    /// How <paramref name="test"/> reaches the symbol: the members between them, each one hop
    /// nearer (<c> — via OrderBookTests.PlaceTwo()</c>), plus — when the walk ended on a member of
    /// the asked type rather than on the type itself — that member. Empty for a test that uses the
    /// symbol directly. Computed only for the tests on the page: one edge read per hop.
    /// </summary>
    private async Task<string> ViaPathAsync(
        ReachableNode test,
        IReadOnlyDictionary<string, ReachableNode> reached,
        IReadOnlyDictionary<string, SymbolNode> seeds,
        IReadOnlyList<SymbolNode> matches,
        CancellationToken cancellationToken)
    {
        var asked = matches.Select(static m => m.Id).ToHashSet(StringComparer.Ordinal);
        var path = new List<SymbolNode>();
        var current = test;
        while (current is not null)
        {
            var outgoing = await _store.GetEdgesAsync(current.Node.Id, EdgeDirection.Outgoing, cancellationToken: cancellationToken).ConfigureAwait(false);
            var targets = outgoing
                .Where(static e => e.Kind != RelationshipKind.Contains)
                .Select(static e => e.TargetId)
                .ToHashSet(StringComparer.Ordinal);
            if (current.Depth <= 1)
            {
                // The last hop lands on a seed: the symbol itself, or one of the type's members.
                if (!targets.Overlaps(asked)
                    && targets.Where(seeds.ContainsKey).Select(id => seeds[id]).OrderBy(static s => s.Fqn, StringComparer.Ordinal).FirstOrDefault() is { } member)
                {
                    path.Add(member);
                }

                break;
            }

            int nearer = current.Depth - 1;
            current = targets
                .Select(id => reached.GetValueOrDefault(id))
                .OfType<ReachableNode>()
                .Where(r => r.Depth == nearer)
                .OrderBy(static r => r.Node.Fqn, StringComparer.Ordinal)
                .FirstOrDefault();
            if (current is not null)
            {
                path.Add(current.Node);
            }
        }

        return path.Count == 0 ? string.Empty : " — via " + string.Join(" → ", path.Select(static n => ShortMemberName(n.Fqn)));
    }

    /// <summary>
    /// <c>Demo.Orders.Tests.OrderBookTests.PlaceTwo()</c> → <c>OrderBookTests.PlaceTwo()</c>: the
    /// containing type and the member, without the namespace (dots inside type arguments or the
    /// parameter list are not split on). A name with fewer than two such segments is kept whole.
    /// </summary>
    internal static string ShortMemberName(string fqn)
    {
        int depth = 0;
        int last = -1;
        int beforeLast = -1;
        foreach (var (c, i) in fqn.Select(static (c, i) => (c, i)))
        {
            if (c is '<')
            {
                depth++;
            }
            else if (c is '>')
            {
                depth--;
            }
            else if (c is '(' && depth == 0)
            {
                break;
            }
            else if (c is '.' && depth == 0)
            {
                beforeLast = last;
                last = i;
            }
        }

        return beforeLast < 0 ? fqn : fqn[(beforeLast + 1)..];
    }
}
