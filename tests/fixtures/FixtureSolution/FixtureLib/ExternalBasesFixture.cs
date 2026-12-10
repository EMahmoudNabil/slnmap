namespace Fixture.Lib.ExternalBases;

// Schema v3 fixture for get_type_hierarchy "up": base types and interfaces declared
// outside the solution. They have no node, so before v3 a type whose only bases were external
// answered as if it had none.

/// <summary>
/// The shape of a pipeline behavior: a generic type whose only base is a framework interface over
/// one of its own type parameters.
/// </summary>
public sealed class OrderValidationBehavior<TRequest, TResponse> : IProgress<TRequest>
{
    public TResponse? Last { get; private set; }

    public void Report(TRequest value)
    {
    }
}

/// <summary>A first-party base whose own bases are external: a class and an interface.</summary>
public abstract class OrderExceptionBase : Exception, IFormattable
{
    public string ToString(string? format, IFormatProvider? formatProvider) => Message;
}

/// <summary>Reaches the external bases only through <see cref="OrderExceptionBase"/>.</summary>
public sealed class OrderRejectedException : OrderExceptionBase
{
}

/// <summary>
/// A framework generic constructed over a concrete type: shown as the type uses it,
/// IComparable&lt;OrderNumber&gt;, and still found by the definition IComparable&lt;T&gt;.
/// </summary>
public sealed class OrderNumber : IComparable<OrderNumber>
{
    public int CompareTo(OrderNumber? other) => 0;
}
