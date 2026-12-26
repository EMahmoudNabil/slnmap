namespace Slnmap.Core.Storage;

/// <summary>A source file as it was when the graph was built: its content hash and, when known, its line fingerprints.</summary>
/// <param name="Path">Absolute path.</param>
/// <param name="ContentHash">SHA-256 of the bytes, lowercase hex.</param>
/// <param name="Lines">
/// <see cref="Freshness.LineFingerprints.Of"/> of the text, which lets a reader find where each line went after
/// an edit. Null for a graph built before they were recorded.
/// </param>
public sealed record FileRecord(string Path, string ContentHash, byte[]? Lines = null);
