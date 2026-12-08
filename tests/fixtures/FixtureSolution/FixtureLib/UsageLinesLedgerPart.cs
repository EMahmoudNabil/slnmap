namespace Fixture.Lib.UsageLines;

// Second part of OrderLedger (see UsageLines.cs). Nothing in UsageLines.cs refers to what this
// part declares, so editing this file alone re-walks this file alone: the type-to-IOrderTotals
// edge is then carried over from the previous graph, and its stored location (in THIS file)
// must be refreshed, not kept.
public sealed partial class OrderLedger
{
    private readonly IOrderTotals? _ledgerTotals = null;

    private decimal LedgerTotal(int orderId) => _ledgerTotals?.Total(orderId) ?? 0m;
}
