using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Slnmap.Mcp;

/// <summary>
/// The database as EF Core itself wrote it down with the last migration: the "ModelSnapshot" class. It holds what
/// no configuration says (a foreign key found by convention, an index from an attribute), and which of two
/// contradicting configurations won.
/// </summary>
internal sealed partial class StoredModel
{
    /// <summary>EF Core leaves this one out of the snapshot: it is what an optional foreign key gets.</summary>
    private const string Unwritten = "ClientSetNull";

    private static readonly ConcurrentDictionary<string, (DateTime Written, long Length, StoredModel Model)> Cache = new(StringComparer.Ordinal);

    private readonly Dictionary<string, Entity> _entities = new(StringComparer.Ordinal);

    /// <summary>A foreign key of <paramref name="Dependent"/>, both types with their full names.</summary>
    /// <param name="Navigation">The property of the dependent that holds the principal; null without one.</param>
    internal sealed record Relation(string Dependent, string Principal, string? Navigation, IReadOnlyList<string> Keys, string OnDelete);

    internal sealed class Entity
    {
        public string? Base { get; set; }

        /// <summary>"(A, B) where [IsDeleted] = 0".</summary>
        public List<string> Unique { get; } = [];

        public List<string> Versions { get; } = [];

        public List<string> Checks { get; } = [];

        public List<Relation> Relations { get; } = [];
    }

    /// <summary>The model of a snapshot file, kept until the file changes; null when it cannot be read.</summary>
    public static StoredModel? Read(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists)
            {
                return null;
            }

            if (Cache.TryGetValue(path, out var cached) && cached.Written == file.LastWriteTimeUtc && cached.Length == file.Length)
            {
                return cached.Model;
            }

            var model = Of(File.ReadAllText(path));
            Cache[path] = (file.LastWriteTimeUtc, file.Length, model);
            return model;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static StoredModel Of(string text)
    {
        var model = new StoredModel();
        string name = string.Empty;
        var entity = new Entity();
        foreach (Match match in Statement().Matches(text))
        {
            string code = match.Value;
            if (match.Groups["entity"] is { Success: true } opened)
            {
                name = opened.Value;
                if (!model._entities.TryGetValue(name, out entity!))
                {
                    model._entities[name] = entity = new Entity();
                }
            }
            else if (match.Groups["principal"] is { Success: true } principal)
            {
                // A one-to-one names the type that holds the key first: HasForeignKey("App.Engine", "CarId").
                var keys = LiteralsIn(ForeignKey().Match(code).Groups[1].Value).Where(k => k != name).ToList();
                entity.Relations.Add(new Relation(
                    name, principal.Value, match.Groups["navigation"] is { Success: true } n ? n.Value : null, keys,
                    Behavior().Match(code) is { Success: true } on ? on.Groups[1].Value : Unwritten));
            }
            else if (match.Groups["columns"] is { Success: true } columns)
            {
                if (code.Contains(".IsUnique()", StringComparison.Ordinal) || code.StartsWith("b.HasAlternateKey", StringComparison.Ordinal))
                {
                    string filter = Filter().Match(code) is { Success: true } where ? $" where {Unescaped(where.Groups[1].Value)}" : string.Empty;
                    entity.Unique.Add($"({string.Join(", ", LiteralsIn(columns.Value))}){filter}");
                }
            }
            else if (match.Groups["property"] is { Success: true } property)
            {
                if (VersionCall().IsMatch(LiteralWithEscapes().Replace(code, "_")))
                {
                    entity.Versions.Add(property.Value);
                }
            }
            else if (match.Groups["base"] is { Success: true } parent)
            {
                entity.Base = parent.Value;
            }
            else if (match.Groups["check"] is { Success: true } check)
            {
                entity.Checks.Add(Unescaped(check.Value));
            }
        }

        return model;
    }

    public Entity? EntityOf(string fqn) => _entities.GetValueOrDefault(fqn);

    /// <summary>The foreign keys that point to an entity, or to a type it inherits its table from.</summary>
    public IReadOnlyList<Relation> PointingTo(string fqn)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (string? name = fqn; name is not null && names.Add(name);)
        {
            name = EntityOf(name)?.Base;
        }

        return [.. _entities.Values.SelectMany(static e => e.Relations).Where(r => names.Contains(r.Principal))];
    }

    internal static string Unescaped(string literal) => literal.Replace("\\\"", "\"", StringComparison.Ordinal).Replace(@"\\", @"\", StringComparison.Ordinal);

    private static IEnumerable<string> LiteralsIn(string code) => Literal().Matches(code).Select(static m => m.Groups[1].Value);

    [GeneratedRegex(
        @"\bmodelBuilder\.Entity\(""(?<entity>[^""]+)"""
        + @"|\bb\.HasOne\(""(?<principal>[^""]+)""(?:,\s*(?:""(?<navigation>\w+)""|null|\(string\)null))?\)[^;]*;"
        + @"|\bb\.(?:HasIndex|HasAlternateKey)\((?<columns>[^)]*)\)(?:[^;""]|""(?:[^""\\]|\\.)*"")*;"
        + @"|\bb\.Property<[^;(]*>\(""(?<property>\w+)""\)(?:[^;""]|""(?:[^""\\]|\\.)*"")*;"
        + @"|\bb\.HasBaseType\(""(?<base>[^""]+)""\)"
        + @"|\.HasCheckConstraint\(""[^""]*"",\s*""(?<check>(?:[^""\\]|\\.)*)""", RegexOptions.CultureInvariant)]
    private static partial Regex Statement();

    [GeneratedRegex(@"\.HasForeignKey\(([^)]*)\)")]
    private static partial Regex ForeignKey();

    [GeneratedRegex(@"\.HasFilter\(""((?:[^""\\]|\\.)*)""\)")]
    private static partial Regex Filter();

    [GeneratedRegex(@"\.(IsConcurrencyToken|IsRowVersion)\(\)")]
    private static partial Regex VersionCall();

    [GeneratedRegex(@"""(?:[^""\\]|\\.)*""")]
    private static partial Regex LiteralWithEscapes();

    [GeneratedRegex(@"DeleteBehavior\.(\w+)")]
    private static partial Regex Behavior();

    [GeneratedRegex(@"""([^""]*)""")]
    private static partial Regex Literal();
}
