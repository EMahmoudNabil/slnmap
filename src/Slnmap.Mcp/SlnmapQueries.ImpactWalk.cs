using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

public sealed partial class SlnmapQueries
{
    /// <summary>Where a walk stops. One symbol needs little; what a whole branch changed reaches more, and is asked for once.</summary>
    /// <param name="WholeTypes">
    /// A changed type stands for its members too: "what depends on this class". Without it every changed member is a
    /// target of its own, and a constructor stands for its type: that is what whoever creates one names.
    /// </param>
    /// <param name="Traversal">The most symbols one walk returns.</param>
    /// <param name="Indirect">Beyond this many impacted symbols, interfaces and mediator requests are not followed any more.</param>
    /// <param name="Calls">Beyond this many frontend calls, the pages behind them are not looked for.</param>
    private sealed record WalkLimits(bool WholeTypes, int Traversal, int Indirect, int Calls)
    {
        public static readonly WalkLimits OfOneSymbol = new(WholeTypes: true, ImpactTraversalCap, IndirectExpansionCap, ImpactCallsFollowed);

        public static readonly WalkLimits OfADiff = new(WholeTypes: false, 50_000, 20_000, TraversalStarts);
    }

    /// <summary>What a change reaches, and how it got there.</summary>
    /// <param name="Seeds">What was walked from: the targets, their members and the interface or base members in front of them.</param>
    /// <param name="Impacted">Everything found, by id, without the targets.</param>
    /// <param name="Implementers">What implements or overrides a target, and changes with it.</param>
    /// <param name="Contracts">The interface and base members a target implements: its callers hold those.</param>
    /// <param name="WrittenSince">What was found in lines the graph does not have yet.</param>
    /// <param name="ViaRequests">Through how many mediator requests the walk went.</param>
    /// <param name="Capped">Whether the walk stopped at <see cref="WalkLimits.Traversal"/>.</param>
    private sealed record ImpactWalk(
        Dictionary<string, SymbolNode> Seeds,
        Dictionary<string, ReachableNode> Impacted,
        IReadOnlyList<SymbolNode> Implementers,
        IReadOnlyList<BaseMember> Contracts,
        WrittenPath WrittenSince,
        int ViaRequests,
        bool Capped);

    /// <summary>
    /// Everything that depends on the targets: up the references, through interfaces, base members and mediator
    /// requests, and from the frontend calls on to the pages.
    /// </summary>
    private async Task<ImpactWalk> WalkImpactAsync(
        IReadOnlyList<SymbolNode> targets, int depth, WalkLimits limits, CancellationToken cancellationToken)
    {
        // Seeds are the nodes we traverse dependents from. `changing` is the API surface actually
        // being modified (it is the change, not something impacted by it) and is removed at the end.
        var seeds = targets.ToDictionary(n => n.Id, n => n, StringComparer.Ordinal);
        var changing = new HashSet<string>(targets.Select(m => m.Id), StringComparer.Ordinal);
        var implementers = new List<SymbolNode>();
        var contracts = new List<BaseMember>();
        foreach (var target in targets)
        {
            if (!limits.WholeTypes && IsTypeKind(target.Kind))
            {
                continue; // its members were looked at one by one
            }

            if (target.Kind is NodeKind.Class or NodeKind.Record or NodeKind.Struct)
            {
                // Callers name a type's members, or hold the interface it implements, far more often
                // than they name the type: an injected service would otherwise reach nothing.
                foreach (var member in await MembersOfAsync(target.Id, cancellationToken).ConfigureAwait(false))
                {
                    seeds[member.Id] = member;
                    changing.Add(member.Id);

                    // The members of a nested type are here too; those look up their own type.
                    bool own = member.Fqn.StartsWith($"{target.Fqn}.{member.Name}", StringComparison.Ordinal);
                    contracts.AddRange(await SeedImplementedMembersAsync(member, seeds, cancellationToken, own ? target : null).ConfigureAwait(false));
                }
            }
            else if (target.Kind == NodeKind.Interface)
            {
                await ExpandInterfaceTypeAsync(target, seeds, changing, implementers, cancellationToken).ConfigureAwait(false);
            }
            else if (target.Kind == NodeKind.Constructor && !limits.WholeTypes)
            {
                var typeOf = await ContainersOfAsync([target.Id], cancellationToken).ConfigureAwait(false);
                foreach (var type in await _store.GetNodesByIdsAsync(typeOf.Values, cancellationToken).ConfigureAwait(false))
                {
                    seeds.TryAdd(type.Id, type);
                }
            }
            else
            {
                // An interface member: its concrete implementations/overrides also break on a change.
                await ExpandInterfaceMembersAsync(target, seeds, implementers, cancellationToken).ConfigureAwait(false);
                contracts.AddRange(await SeedImplementedMembersAsync(target, seeds, cancellationToken).ConfigureAwait(false));
            }
        }

        // One walk from all seeds: shortest depth from any of them, and a type with a hundred members
        // costs one query, not a hundred.
        var impacted = new Dictionary<string, ReachableNode>(StringComparer.Ordinal);
        bool capped = false; // the totals are then a lower bound
        foreach (string[] some in seeds.Keys.Chunk(TraversalStarts).ToList())
        {
            var walked = await _store.TraverseAsync(some, EdgeDirection.Incoming, depth, limits.Traversal, cancellationToken).ConfigureAwait(false);
            capped |= walked.Count >= limits.Traversal;
            foreach (var reached in walked.Where(r => !seeds.ContainsKey(r.Node.Id)))
            {
                if (!impacted.TryGetValue(reached.Node.Id, out var known) || reached.Depth < known.Depth)
                {
                    impacted[reached.Node.Id] = reached;
                }
            }
        }

        // The implementing members themselves are impacted (they must change with the interface).
        foreach (var member in implementers)
        {
            impacted.TryAdd(member.Id, new ReachableNode(member, 1));
        }

        // A mediator handler is called through its request type, never directly: continue from the request.
        // The same holds for a class member reached on the way whose callers hold its interface. Each hop can
        // expose the next one, so repeat until nothing new appears (bounded: a huge blast radius needs no more).
        int viaRequests = 0;
        var checkedForRequests = new HashSet<string>(StringComparer.Ordinal);
        var checkedForContracts = new HashSet<string>(StringComparer.Ordinal);
        var writtenSince = new WrittenPath();
        for (int round = 0; round < MaxIndirectRounds && impacted.Count <= limits.Indirect; round++)
        {
            int before = impacted.Count;
            await FollowWrittenLinesAsync(targets, seeds.Values, impacted, changing, depth, writtenSince, cancellationToken).ConfigureAwait(false);
            viaRequests += await FollowMediatorRequestsAsync(targets, impacted, checkedForRequests, cancellationToken).ConfigureAwait(false);
            await FollowImplementedMembersAsync(impacted, changing, checkedForContracts, cancellationToken).ConfigureAwait(false);
            if (!limits.WholeTypes)
            {
                await FollowConstructorsAsync(impacted, changing, checkedForContracts, depth, limits.Traversal, cancellationToken).ConfigureAwait(false);
            }

            if (impacted.Count == before)
            {
                break;
            }
        }

        // The depth of the C# side ends about where the frontend begins: go on from the calls to the pages.
        var calls = impacted.Values.Where(static r => r.Node.Kind == NodeKind.FrontendCallSite).ToDictionary(static r => r.Node.Id, static r => r.Depth, StringComparer.Ordinal);
        if (calls.Count > 0 && calls.Count <= limits.Calls && impacted.Count <= limits.Indirect)
        {
            int nearest = calls.Values.Min();
            foreach (var reached in await _store.TraverseAsync(calls.Keys, EdgeDirection.Incoming, FrontendImpactDepth, limits.Traversal, cancellationToken).ConfigureAwait(false))
            {
                impacted.TryAdd(reached.Node.Id, reached with { Depth = nearest + reached.Depth });
            }
        }

        // The symbols under change (the interface and its own members) are not their own dependents.
        foreach (var id in changing)
        {
            impacted.Remove(id);
        }

        return new ImpactWalk(seeds, impacted, implementers, contracts, writtenSince, viaRequests, capped);
    }

    /// <summary>
    /// Goes on from a constructor to who uses its type. "new Rules()" refers to the type, so without this what a
    /// constructor calls (a shared rule of a validator, for one) seems to be used by nobody.
    /// </summary>
    private async Task FollowConstructorsAsync(
        Dictionary<string, ReachableNode> impacted, HashSet<string> changing, HashSet<string> followed, int depth, int cap, CancellationToken cancellationToken)
    {
        var constructors = impacted.Values.Where(r => r.Node.Kind == NodeKind.Constructor && r.Depth < depth && followed.Add(r.Node.Id)).ToList();
        var typeOf = await ContainersOfAsync(constructors.Select(static r => r.Node.Id), cancellationToken).ConfigureAwait(false);
        foreach (var sameDepth in constructors.GroupBy(static r => r.Depth).OrderBy(static g => g.Key))
        {
            var types = sameDepth.Select(r => typeOf.GetValueOrDefault(r.Node.Id)).OfType<string>().ToHashSet(StringComparer.Ordinal);
            foreach (var user in await _store.TraverseAsync(types, EdgeDirection.Incoming, depth - sameDepth.Key, cap, cancellationToken).ConfigureAwait(false))
            {
                if (!changing.Contains(user.Node.Id))
                {
                    impacted.TryAdd(user.Node.Id, user with { Depth = sameDepth.Key + user.Depth });
                }
            }
        }
    }
}
