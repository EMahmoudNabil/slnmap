namespace Slnmap.Mcp;

/// <summary>
/// How much of an answer the reader has to look up again. Registered by <see cref="McpServerHost"/>, so
/// a tool method receives it the way it receives the store.
/// </summary>
/// <param name="ShowCode">
/// True for an agent: a row says where, in which member, and what the line says, so the file need not be
/// opened to see it. False prints the full symbol names that scripts parse (<c>slnmap serve --full</c>).
/// </param>
public sealed record AnswerStyle(bool ShowCode)
{
    public static AnswerStyle Full { get; } = new(ShowCode: false);

    public static AnswerStyle WithCode { get; } = new(ShowCode: true);
}
