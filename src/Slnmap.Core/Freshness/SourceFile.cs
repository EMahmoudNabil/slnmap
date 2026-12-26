using System.Security.Cryptography;
using Slnmap.Core.Storage;

namespace Slnmap.Core.Freshness;

/// <summary>Reads a source file into the <see cref="FileRecord"/> a graph keeps of it.</summary>
public static class SourceFile
{
    /// <summary>The record of a file as it is on disk now, or null when it cannot be read.</summary>
    public static FileRecord? Read(string path)
    {
        if (ReadBytes(path) is not { } bytes)
        {
            return null;
        }

        using var reader = new StreamReader(new MemoryStream(bytes, writable: false), detectEncodingFromByteOrderMarks: true);
        return new FileRecord(path, HashOf(bytes), LineFingerprints.Of(reader.ReadToEnd()));
    }

    /// <summary>The content hash of a file as it is on disk now, or null when it cannot be read.</summary>
    public static string? HashOf(string path) => ReadBytes(path) is { } bytes ? HashOf(bytes) : null;

    private static string HashOf(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static byte[]? ReadBytes(string path)
    {
        try
        {
            return File.ReadAllBytes(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
