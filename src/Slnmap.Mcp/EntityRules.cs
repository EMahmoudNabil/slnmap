using System.Text;
using System.Text.RegularExpressions;

namespace Slnmap.Mcp;

/// <summary>
/// What the database refuses or does by itself for an entity, read from its EF Core configuration: unique
/// indexes, the row version, the filter of every query, check constraints, and what a delete does to the rows
/// that point to it. The last is written in the configuration of the other entity, which is why it is missed.
/// </summary>
/// <remarks>Reads the text, like <see cref="MemberChecks"/>. A rule it does not understand is left out.</remarks>
internal sealed partial record EntityRules(IReadOnlyList<string> Unique, IReadOnlyList<string> Versions, string? Filter, IReadOnlyList<string> Checks, IReadOnlyList<EntityRules.Relation> Relations)
{
    /// <param name="Here">The property of the configured entity that holds the other one; empty when it is not named.</param>
    /// <param name="Other">The other entity when only its type is named: HasOne&lt;Shop&gt;().</param>
    /// <param name="There">The property of the other entity that holds this one.</param>
    /// <param name="Keys">The foreign key.</param>
    /// <param name="Holder">The type that has the key, when it is named: HasForeignKey&lt;Engine&gt;(...) of a one-to-one, where either side can be it.</param>
    /// <param name="IsPrincipal">HasMany: the other entity is the one that points here.</param>
    /// <param name="OnDelete">Restrict, Cascade ...; null when none is written.</param>
    internal sealed record Relation(string Here, string? Other, string There, IReadOnlyList<string> Keys, string? Holder, bool IsPrincipal, string? OnDelete);

    public static readonly EntityRules None = new([], [], null, [], []);

    private readonly record struct Call(string Name, string Type, string Arguments);

    public static EntityRules Of(IReadOnlyList<(int Number, string Text)> lines)
    {
        var code = new CodeText(string.Join('\n', lines.Select(static l => l.Text)));
        var unique = new List<string>();
        var versions = new List<string>();
        var checks = new List<string>();
        var relations = new List<Relation>();
        string? filter = null;
        foreach (var calls in StatementsOf(code))
        {
            string ArgumentsOf(string name) => calls.FirstOrDefault(c => c.Name == name).Arguments ?? string.Empty;
            bool Has(string name) => calls.Any(c => c.Name == name);
            if (Has("HasIndex") && Has("IsUnique") && ArgumentsOf("IsUnique") != "false")
            {
                string where = Literal().Match(ArgumentsOf("HasFilter")) is { Success: true } match ? $" where {StoredModel.Unescaped(match.Groups[1].Value)}" : string.Empty;
                unique.Add($"({string.Join(", ", MembersIn(ArgumentsOf("HasIndex")))}){where}");
            }

            if (Has("HasAlternateKey"))
            {
                unique.Add($"({string.Join(", ", MembersIn(ArgumentsOf("HasAlternateKey")))})");
            }

            if (Has("IsRowVersion") || (Has("IsConcurrencyToken") && ArgumentsOf("IsConcurrencyToken") != "false"))
            {
                versions.AddRange(MembersIn(ArgumentsOf("Property")));
            }

            if (Has("HasQueryFilter"))
            {
                string lambda = ArgumentsOf("HasQueryFilter");
                int arrow = lambda.IndexOf("=>", StringComparison.Ordinal);
                filter = arrow < 0 ? lambda : lambda[(arrow + 2)..].Trim();
            }

            // Also inside ToTable(t => t.HasCheckConstraint(name, sql)).
            foreach (var call in calls)
            {
                checks.AddRange(CheckConstraint().Matches($".{call.Name}({call.Arguments})").Select(static m => StoredModel.Unescaped(m.Groups[1].Value)));
            }

            if (calls.FirstOrDefault(static c => c.Name is "HasOne" or "HasMany") is { Name: { } side } relation)
            {
                string holder = calls.FirstOrDefault(static c => c.Name == "HasForeignKey").Type ?? string.Empty;
                if (Has("WithOne") && side == "HasOne" && holder.Length == 0)
                {
                    // One-to-one without the type that has the key: which row the delete is about is not written here.
                    continue;
                }

                relations.Add(new Relation(
                    string.Join(", ", MembersIn(relation.Arguments)), relation.Type.Length > 0 ? relation.Type : null, string.Join(", ", MembersIn(ArgumentsOf(Has("WithOne") ? "WithOne" : "WithMany"))),
                    MembersIn(ArgumentsOf("HasForeignKey")), holder.Length > 0 ? holder : null, side == "HasMany" && Has("WithOne"), Behavior().Match(ArgumentsOf("OnDelete")) is { Success: true } on ? on.Groups[1].Value : null));
            }
        }

        return new EntityRules(unique, versions, filter, checks, relations);
    }

    /// <summary>
    /// These rules with what the last migration knows on top: an index from an attribute or a base class, and the
    /// value of a filter that the code builds. A unique index the migration does not have yet says so.
    /// </summary>
    public EntityRules With(StoredModel.Entity stored)
    {
        static string ColumnsOf(string unique) => unique[..(unique.IndexOf(')', StringComparison.Ordinal) + 1)];
        static string Compact(string unique) => unique.Replace(" ", string.Empty, StringComparison.Ordinal);
        var later = Unique.Where(u => !stored.Unique.Any(s => Compact(s) == Compact(u)
                || (ColumnsOf(s) == ColumnsOf(u) && (ColumnsOf(u) == u || u.Contains('{', StringComparison.Ordinal)))))
            .Select(static u => u + " (written, not in the last migration)");
        return this with
        {
            Unique = [.. stored.Unique, .. later],
            Versions = [.. stored.Versions.Union(Versions, StringComparer.Ordinal)],
            Checks = stored.Checks.Count > 0 ? stored.Checks : Checks,
        };
    }

    /// <summary>The rules that a write runs into, on one line; empty when there is none.</summary>
    public string OneLine()
    {
        var parts = new List<string>();
        if (Unique.Count > 0)
        {
            parts.Add($"unique {string.Join(", ", Unique)}");
        }

        if (Versions.Count > 0)
        {
            parts.Add($"row version {string.Join(", ", Versions)} (a stale save fails)");
        }

        if (Checks.Count > 0)
        {
            parts.Add($"check {string.Join("; ", Checks)}");
        }

        if (Filter is not null)
        {
            parts.Add($"every query is filtered by {Filter}");
        }

        return string.Join("; ", parts);
    }

    /// <summary>The calls of each statement, outermost only: "builder.HasIndex(...).IsUnique()" is HasIndex and IsUnique.</summary>
    private static IEnumerable<List<Call>> StatementsOf(CodeText code)
    {
        var calls = new List<Call>();
        for (int i = 0; i < code.Length; i++)
        {
            if (code.Mask[i] is ';' or '{' or '}')
            {
                if (calls.Count > 0)
                {
                    yield return calls;
                    calls = [];
                }

                continue;
            }

            if (code.Mask[i] != '(')
            {
                continue;
            }

            int close = CodeText.ClosingOf(code.Mask, i);
            if (CalledName().Match(code.Mask[..i][Math.Max(0, i - 200)..]) is { Success: true } name)
            {
                calls.Add(new Call(name.Groups[1].Value, name.Groups[2].Value, code.OneLine(i + 1, close).Text));
            }

            i = close;
        }

        if (calls.Count > 0)
        {
            yield return calls;
        }
    }

    /// <summary>"x => new { x.A, x.B.C }", "nameof(Order.A)" and "\"A\"" name the members A, B.C ...</summary>
    private static List<string> MembersIn(string arguments)
    {
        if (LambdaOf().Match(arguments) is { Success: true } lambda)
        {
            return [.. Regex.Matches(arguments[(lambda.Index + lambda.Length)..], $@"(?<![\w.]){lambda.Groups[1].Value}!?\.([\w.!]+)", RegexOptions.CultureInvariant)
                .Select(static m => m.Groups[1].Value.Replace("!", string.Empty, StringComparison.Ordinal))];
        }

        return [.. NamedMember().Matches(arguments).Select(static m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)];
    }

    [GeneratedRegex(@"\.(\w+)\s*(?:<(?:[\w.]+\.)?([^()]*)>)?\s*$")]
    private static partial Regex CalledName();

    [GeneratedRegex(@"^\s*\(?\s*(\w+)\s*\)?\s*=>")]
    private static partial Regex LambdaOf();

    [GeneratedRegex(@"nameof\((?:\w+\.)*(\w+)\)|""(\w+)""")]
    private static partial Regex NamedMember();

    [GeneratedRegex(@"""((?:[^""\\]|\\.)*)""")]
    private static partial Regex Literal();

    [GeneratedRegex(@"\.HasCheckConstraint\([^,]*,\s*[$@]*""((?:[^""\\]|\\.)*)""")]
    private static partial Regex CheckConstraint();

    [GeneratedRegex(@"DeleteBehavior\.(\w+)")]
    private static partial Regex Behavior();
}
