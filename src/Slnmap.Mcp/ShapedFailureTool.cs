using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

/// <summary>
/// The single choke point every tool call flows through (all 15 tools are wrapped at registration
/// in <see cref="McpServerHost"/>): pre-dispatch argument validation against the tool's own
/// advertised schema, and a catch-all that converts any escaping exception into the canonical
/// failure payload. Both paths return NORMAL tool results (never protocol-level isError), so
/// sanitization is structural — no handler can leak a stack trace, file path, or internal type
/// name into a payload, because no handler exception ever reaches one. Full exception detail
/// still goes to stderr: stderr is for humans, the payload is the API.
/// </summary>
internal sealed class ShapedFailureTool : DelegatingMcpServerTool
{
    private readonly IGraphStore? _store;
    private readonly GitHeadCache? _heads;
    private readonly bool _fullOutput;
    private readonly LiveGraphStore? _live;
    private readonly BackgroundUpdate? _updates;

    /// <param name="store">
    /// The graph store, used to prefix every successful answer with the not-restored warning when
    /// the graph has one (v0.14.0). Null skips the notes.
    /// </param>
    /// <param name="heads">
    /// The server-wide HEAD cache behind the stale-graph warning, prefixed when the
    /// repository's HEAD has moved off the commit the graph was built from. Null skips that note.
    /// </param>
    /// <param name="fullOutput">Leaves names and paths in full instead of shortening them (<see cref="AnswerCompactor"/>).</param>
    /// <param name="updates">Brings the graph up to date when files changed; null leaves that to the user.</param>
    public ShapedFailureTool(McpServerTool innerTool, IGraphStore? store = null, GitHeadCache? heads = null, bool fullOutput = false, BackgroundUpdate? updates = null)
        : base(innerTool)
    {
        _store = store;
        _live = store as LiveGraphStore;
        _heads = heads;
        _fullOutput = fullOutput;
        _updates = updates;
    }

    public override async ValueTask<CallToolResult> InvokeAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken = default)
    {
        ToolCallValidator.AcceptSubjectNames(ProtocolTool.InputSchema, request.Params?.Arguments);
        if (ToolCallValidator.Validate(ProtocolTool.InputSchema, request.Params?.Arguments) is { } invalid)
        {
            return Failure(invalid);
        }

        try
        {
            using var reads = _store?.KeepOpen();
            if (_live is not null)
            {
                await RefreshAsync(_live, cancellationToken).ConfigureAwait(false);
            }

            var result = await base.InvokeAsync(request, cancellationToken).ConfigureAwait(false);
            if (_live is not null && await _live.IsAnotherBuildAsync(cancellationToken).ConfigureAwait(false))
            {
                // The graph was updated while it was read: half of the answer can be from before.
                await RefreshAsync(_live, cancellationToken).ConfigureAwait(false);
                result = await base.InvokeAsync(request, cancellationToken).ConfigureAwait(false);
            }

            AddChangeNote(result, request.Params?.Arguments);
            await CompactAsync(result, cancellationToken).ConfigureAwait(false);
            return await WithNotesAsync(result, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            // Humans tailing the server get the whole story; the model gets a sanitized,
            // actionable payload (the call was well-formed — environmental failures are worth
            // one retry; a persistent one usually means the graph db needs a rebuild).
            Console.Error.WriteLine($"[slnmap] tool '{ProtocolTool.Name}' failed: {e}");
            return Failure(ToolFailure.InternalError(
                $"'{ProtocolTool.Name}' failed unexpectedly while executing. The call was well-formed — retry once; "
                + "if it persists, the graph database may be missing or corrupt: re-run 'slnmap analyze' and try again."));
        }
    }

    /// <summary>Failing to look at the files never fails the call: the graph still answers, as it was built.</summary>
    private async Task RefreshAsync(LiveGraphStore live, CancellationToken cancellationToken)
    {
        try
        {
            await live.RefreshAsync(cancellationToken).ConfigureAwait(false);
            _updates?.Consider(live.Changes);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Console.Error.WriteLine($"[slnmap] could not compare the files with the graph: {e.Message}");
        }
    }

    /// <summary>Puts <see cref="ChangeNote"/> before a prose answer; it is shortened together with the answer.</summary>
    private void AddChangeNote(CallToolResult result, IEnumerable<KeyValuePair<string, System.Text.Json.JsonElement>>? arguments)
    {
        if (_live is not null
            && result.IsError != true
            && result.Content is [TextContentBlock first, ..]
            && !ToolFailure.IsFailurePayload(first.Text)
            && ChangeNote.For(_live.Changes, arguments, first.Text, _updates) is { } note)
        {
            first.Text = note + Environment.NewLine + Environment.NewLine + first.Text;
        }
    }

    private async Task CompactAsync(CallToolResult result, CancellationToken cancellationToken)
    {
        if (_fullOutput
            || _store is null
            || result.IsError == true
            || result.Content is not [TextContentBlock first, ..]
            || ToolFailure.IsFailurePayload(first.Text))
        {
            return;
        }

        var meta = await _store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
        first.Text = AnswerCompactor.Compact(
            first.Text,
            ProtocolTool.Name,
            meta.GetValueOrDefault(MetaKeys.SolutionPath),
            meta.GetValueOrDefault(MetaKeys.FrontendGitRepoRoot));
        if (ProtocolTool.Name == "explain")
        {
            first.Text = ExplainLimit.Fit(first.Text);
        }
    }

    /// <summary>
    /// Prefixes the stale-graph and not-restored warnings to a successful prose answer. Failure
    /// payloads are left untouched (they must stay machine-parseable), and a failure to read a note
    /// never fails the call — the answer is still returned.
    /// </summary>
    private async Task<CallToolResult> WithNotesAsync(CallToolResult result, CancellationToken cancellationToken)
    {
        if (_store is null
            || result.IsError == true
            || result.Content is not [TextContentBlock first, ..]
            || ToolFailure.IsFailurePayload(first.Text))
        {
            return result;
        }

        var queries = new SlnmapQueries(_store);
        var notes = new List<string>(2);
        if (_heads is not null
            && await ReadNoteAsync("stale-graph", () => queries.StaleGraphNoteAsync(_heads, _live?.Changes, cancellationToken)).ConfigureAwait(false) is { } stale)
        {
            notes.Add(stale);
        }

        if (await ReadNoteAsync("not-restored", () => queries.NotRestoredNoteAsync(cancellationToken)).ConfigureAwait(false) is { } notRestored)
        {
            notes.Add(notRestored);
        }

        if (notes.Count > 0)
        {
            first.Text = string.Join(Environment.NewLine, notes) + Environment.NewLine + Environment.NewLine + first.Text;
        }

        return result;
    }

    /// <summary>A note that can't be read is skipped (and reported on stderr), never a failed call.</summary>
    private static async Task<string?> ReadNoteAsync(string name, Func<Task<string?>> read)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Console.Error.WriteLine($"[slnmap] could not read the {name} note: {e.Message}");
            return null;
        }
    }

    private static CallToolResult Failure(string payload) => new()
    {
        Content = [new TextContentBlock { Text = payload }],
        // Deliberately NOT IsError: clients render protocol-level errors inconsistently; a normal
        // result with a machine-checkable status field always reaches the model.
    };
}
