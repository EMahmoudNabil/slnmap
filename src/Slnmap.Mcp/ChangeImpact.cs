namespace Slnmap.Mcp;

/// <summary>What the changes of a work tree reach: the answer of <c>slnmap changes</c>, complete, for a script to read.</summary>
public sealed partial record ChangeImpact
{
    /// <summary>What the files were compared with, one for each repository.</summary>
    public required IReadOnlyList<ComparedRepository> ComparedWith { get; init; }

    /// <summary>A repository that could not be compared, with the reason. What changed there is not in the answer.</summary>
    public required IReadOnlyList<string> NotCompared { get; init; }

    /// <summary>The changed symbols, by file and line.</summary>
    public required IReadOnlyList<ChangedSymbol> Symbols { get; init; }

    /// <summary>"PUT /api/orders/{id}", nearest first, as every list of what is reached.</summary>
    public required IReadOnlyList<string> Endpoints { get; init; }

    /// <summary>The calls of the frontend to those endpoints, and the ones in changed code.</summary>
    public required IReadOnlyList<string> FrontendCalls { get; init; }

    /// <summary>The files of the route pages and layouts.</summary>
    public required IReadOnlyList<string> Pages { get; init; }

    /// <summary>The test files, nearest first.</summary>
    public required IReadOnlyList<ReachedTestFile> Tests { get; init; }

    /// <summary>Changed files nothing was followed from, with the reason.</summary>
    public required IReadOnlyList<UnfollowedFile> NotFollowed { get; init; }

    /// <summary>False when the walk stopped at its limit, so that the lists are not everything.</summary>
    public required bool Complete { get; init; }

    /// <summary>What the graph does not know of the files as they are now; null when it is up to date.</summary>
    public string? Note { get; init; }
}

/// <summary>A repository and the commit its files were compared with.</summary>
public sealed record ComparedRepository(string Root, string Commit, int Files);

/// <summary>A symbol on a changed line. <paramref name="Line"/> is null for one that was removed.</summary>
public sealed record ChangedSymbol(string Name, string Kind, string File, int? Line, bool Removed);

/// <summary>A test file to run.</summary>
/// <param name="File">Its path.</param>
/// <param name="Hops">How many references away from the nearest changed symbol; null when it changed itself and no way to the changed code was found.</param>
/// <param name="Changed">Whether the file itself changed.</param>
/// <param name="Tests">The test methods of a C# file that reach the change; a frontend test is known by its file.</param>
public sealed record ReachedTestFile(string File, int? Hops, bool Changed, IReadOnlyList<string> Tests);

/// <summary>A changed file nothing was followed from.</summary>
public sealed record UnfollowedFile(string File, string Reason);
