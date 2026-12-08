namespace Fixture.Lib.UsageLines;

// Schema v3 fixture for find_usages line numbers (S-012): every reference below sits several lines
// after the line its containing member (or type) starts on, so a tool that prints the member's
// line instead of the reference's is caught. The tests locate each line by its text, never by a
// hard-coded number.

public interface IOrderTotals
{
    decimal Total(int orderId);
}

public sealed class OrderSummaryHandler
{
    private readonly int _scale = 1;

    // A field's type is a reference from the CLASS (the field has no body to attribute it to).
    private readonly IOrderTotals _totals;

    public OrderSummaryHandler(
        int scale,
        IOrderTotals totals)
    {
        _scale = scale;
        _totals = totals;
    }

    public string Summarize(int orderId)
    {
        string header = "Order";
        header += "#";
        header += orderId;

        decimal total = _totals.Total(orderId) * _scale;
        return $"{header}: {total}";
    }
}

public sealed class OrderQuery
{
    public OrderQuery Where(string clause) => this;
}

public static class OrderQueries
{
    // The walk visits the outermost call of a chain first: the LAST Where. The first reference in
    // the member is still the one reported.
    public static OrderQuery Recent(OrderQuery query)
    {
        return query
            .Where("open")
            .Where("recent");
    }
}

// The other part (UsageLinesLedgerPart.cs) references IOrderTotals from a field: an edge whose
// source node (this type) is declared in THIS file while the reference is written in that one.
public sealed partial class OrderLedger
{
    public int Count { get; set; }
}
