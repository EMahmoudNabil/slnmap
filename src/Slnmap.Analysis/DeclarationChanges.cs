using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Slnmap.Core.Freshness;

namespace Slnmap.Analysis;

/// <summary>
/// Tells an edit that only its own file can see (inside a body, a comment, a using, a private member) from one
/// that can change what other files refer to. In doubt it is the second: that costs time, never a wrong graph.
/// </summary>
internal static class DeclarationChanges
{
    /// <summary>True when no other file can bind differently because of what changed between the recorded lines and <paramref name="root"/>.</summary>
    public static bool StayInTheFile(LineMap map, SyntaxNode root, SourceText text) => AreOnly(map, root, text, IsPrivate);

    /// <summary>True when no declaration reads differently, private ones included: only bodies, initializers and comments do.</summary>
    public static bool StayInBodies(LineMap map, SyntaxNode root, SourceText text) =>
        AreOnly(map, root, text, static (root, span) => BodyAround(root, span) is not null || IsComment(root, span));

    private static bool AreOnly(LineMap map, SyntaxNode root, SourceText text, Func<SyntaxNode, TextSpan, bool> isAllowed)
    {
        foreach (var (_, start, line, isChanged) in map.Lines())
        {
            string code = line.Trim();
            int from = start + line.IndexOf(code, StringComparison.Ordinal);
            if (isChanged && code.Length > 0
                && (from + code.Length > text.Length || !isAllowed(root, TextSpan.FromBounds(from, from + code.Length))))
            {
                return false;
            }
        }

        // What was removed cannot be read any more, only where it was.
        int next = 0, end = 0;
        foreach (var kept in map.KeptLines())
        {
            if (kept.Recorded != next && !GapIsPrivate(root, end, kept.Start))
            {
                return false;
            }

            next = kept.Recorded + 1;
            end = kept.End;
        }

        return next == map.RecordedLines || GapIsPrivate(root, end, text.Length);
    }

    /// <summary>Lines were removed (or replaced) between two offsets: both ends have to be in one body.</summary>
    private static bool GapIsPrivate(SyntaxNode root, int from, int to) =>
        BodyAround(root, TextSpan.FromBounds(Math.Min(from, to), Math.Max(from, to))) is not null;

    private static bool IsPrivate(SyntaxNode root, TextSpan span)
    {
        if (BodyAround(root, span) is not null || IsComment(root, span))
        {
            return true;
        }

        if (root.DescendantTrivia(span).Any(t => t.IsDirective && t.Span.OverlapsWith(span)))
        {
            return false;
        }

        for (SyntaxNode? node = root.FindNode(span); node is not null; node = node.Parent)
        {
            if (node is UsingDirectiveSyntax { GlobalKeyword.RawKind: 0 })
            {
                return true;
            }

            if (node is MemberDeclarationSyntax member and not BaseTypeDeclarationSyntax and not BaseNamespaceDeclarationSyntax)
            {
                return member.Span.Contains(span) && member.Modifiers.Any(SyntaxKind.PrivateKeyword) && !member.Modifiers.Any(SyntaxKind.ProtectedKeyword);
            }
        }

        return false;
    }

    /// <summary>A comment, but not "#if" and "#nullable".</summary>
    private static bool IsComment(SyntaxNode root, TextSpan span) =>
        !root.DescendantTokens(span, descendIntoTrivia: false).Any(t => t.Span.OverlapsWith(span))
        && !root.DescendantTrivia(span).Any(t => t.IsDirective && t.Span.OverlapsWith(span));

    /// <summary>The body or initializer that holds all of <paramref name="span"/>, braces not included.</summary>
    private static SyntaxNode? BodyAround(SyntaxNode root, TextSpan span)
    {
        if (span.End > root.FullSpan.End)
        {
            return null;
        }

        for (SyntaxNode? node = root.FindNode(span, getInnermostNodeForTie: true); node is not null; node = node.Parent)
        {
            var inside = node switch
            {
                BlockSyntax block => TextSpan.FromBounds(block.OpenBraceToken.Span.End, Math.Max(block.OpenBraceToken.Span.End, block.CloseBraceToken.SpanStart)),
                ArrowExpressionClauseSyntax arrow => TextSpan.FromBounds(arrow.ArrowToken.Span.End, arrow.Span.End),
                EqualsValueClauseSyntax value => TextSpan.FromBounds(value.EqualsToken.Span.End, value.Span.End),
                _ => default,
            };
            if (inside.IsEmpty || !inside.Contains(span))
            {
                continue;
            }

            var owner = node.Ancestors().FirstOrDefault(static a => a is MemberDeclarationSyntax);
            switch (owner)
            {
                // The value of a constant is read where it is used (a route), a default value where it is called.
                case FieldDeclarationSyntax field when field.Modifiers.Any(SyntaxKind.ConstKeyword):
                case EnumMemberDeclarationSyntax:
                case null:
                    return null;
                case BaseMethodDeclarationSyntax method when method.ParameterList.Span.Contains(span):
                    return null;

                // A helper that registers endpoints is read into the registrations that call it.
                case BaseMethodDeclarationSyntax method when method.ParameterList.Parameters.Any(static p =>
                    p.Type?.ToString() is { } type && (type.Contains("RouteBuilder", StringComparison.Ordinal) || type.Contains("RouteGroupBuilder", StringComparison.Ordinal) || type.Contains("WebApplication", StringComparison.Ordinal))):
                    return null;
                default:
                    return node;
            }
        }

        return null;
    }
}
