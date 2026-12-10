namespace Fixture.Lib.UsageLines;

// Second part of OrderLedger (see UsageLines.cs). Nothing in UsageLines.cs refers to what this
// part declares, so editing this file alone re-walks this file alone: the edge from the
// _ledgerTotals field to IOrderTotals (its declared type) must carry its new stored location
// (in THIS file), not the previous graph's.
public sealed partial class OrderLedger
{
    private readonly IOrderTotals? _ledgerTotals = null;

    private decimal LedgerTotal(int orderId) => _ledgerTotals?.Total(orderId) ?? 0m;
}
