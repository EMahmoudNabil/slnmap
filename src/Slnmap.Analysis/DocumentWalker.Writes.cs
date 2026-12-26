using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Slnmap.Analysis;

/// <summary>Which mentions of a property or field change it: the question behind "who sets the status".</summary>
internal sealed partial class DocumentWalker
{
    /// <summary>What changes a collection or a DbSet when it is called on it.</summary>
    private static readonly HashSet<string> CollectionWriters = new(StringComparer.Ordinal)
    {
        "Add", "AddAsync", "AddRange", "AddRangeAsync", "Attach", "AttachRange", "Clear", "Insert", "InsertRange", "Push", "Enqueue",
        "Remove", "RemoveAll", "RemoveAt", "RemoveRange", "TryAdd", "TryRemove", "UnionWith", "ExceptWith", "Update", "UpdateRange",
    };

    /// <summary>What ends a query and changes the rows it found, whatever was called in between.</summary>
    private static readonly HashSet<string> QueryWriters = new(StringComparer.Ordinal)
    {
        "ExecuteDelete", "ExecuteDeleteAsync", "ExecuteUpdate", "ExecuteUpdateAsync",
    };

    private static bool IsWritten(SimpleNameSyntax name, ISymbol symbol)
    {
        if (symbol is not (IPropertySymbol or IFieldSymbol { IsConst: false }))
        {
            return false;
        }

        // "order.Status" and "this.Status" are written as a whole; so is "(order.Status)".
        ExpressionSyntax written = name;
        while (written.Parent is ParenthesizedExpressionSyntax
            || (written.Parent is MemberAccessExpressionSyntax access && access.Name == written)
            || (written.Parent is MemberBindingExpressionSyntax binding && binding.Name == written))
        {
            written = (ExpressionSyntax)written.Parent;
        }

        return written.Parent switch
        {
            // Also "new Order { Status = … }", "order with { Status = … }" and "??=".
            AssignmentExpressionSyntax assignment => assignment.Left == written,
            PostfixUnaryExpressionSyntax postfix => postfix.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression,
            PrefixUnaryExpressionSyntax prefix => prefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression,
            ArgumentSyntax { RefKindKeyword.RawKind: (int)SyntaxKind.OutKeyword or (int)SyntaxKind.RefKeyword } => true,
            ArgumentSyntax { Parent: TupleExpressionSyntax { Parent: AssignmentExpressionSyntax deconstruction } tuple } => deconstruction.Left == tuple,

            // "calls.SetProperty(o => o.Status, …)" of ExecuteUpdate.
            LambdaExpressionSyntax { Parent: ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax call } arguments } argument } =>
                arguments.Arguments[0] == argument && CalledName(call) == "SetProperty",
            _ => ChangesWhatItHolds(written, IsCollection((symbol as IPropertySymbol)?.Type ?? ((IFieldSymbol)symbol).Type)),
        };
    }

    /// <summary>"context.Orders.Add(…)", "order.Lines.Clear()", "context.Orders.Where(…).ExecuteDeleteAsync()".</summary>
    private static bool ChangesWhatItHolds(ExpressionSyntax held, bool collection)
    {
        SyntaxNode current = held;
        for (bool direct = true; ; direct = false)
        {
            InvocationExpressionSyntax? call = current.Parent switch
            {
                MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax invoked } access when access.Expression == current => invoked,
                ConditionalAccessExpressionSyntax { WhenNotNull: InvocationExpressionSyntax { Expression: MemberBindingExpressionSyntax } invoked } access when access.Expression == current => invoked,
                _ => null,
            };
            if (call is null || CalledName(call) is not { } called)
            {
                return false;
            }

            if (QueryWriters.Contains(called) || (direct && collection && CollectionWriters.Contains(called)))
            {
                return true;
            }

            current = call;
        }
    }

    /// <summary>"Name.Remove(3)" and "Created.Add(span)" change nothing, and neither does an immutable list.</summary>
    private static bool IsCollection(ITypeSymbol type) =>
        type.SpecialType != SpecialType.System_String
        && type.ContainingNamespace?.Name != "Immutable"
        && (type.SpecialType == SpecialType.System_Collections_IEnumerable || type.AllInterfaces.Any(static i => i.SpecialType == SpecialType.System_Collections_IEnumerable));

    private static string? CalledName(InvocationExpressionSyntax call) => call.Expression switch
    {
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
        _ => null,
    };
}
