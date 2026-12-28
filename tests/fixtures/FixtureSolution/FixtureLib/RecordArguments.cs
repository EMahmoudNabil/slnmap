namespace Fixture.Lib;

/// <summary>A record whose properties are parameters, every way to pass them, and ways to name the type that create none.</summary>
public record StockTransfer(int From, int To, bool Urgent = false)
{
    public const int MaxLines = 50;

    public static int CountLines(string text) => text.Split('\n').Length;

    public static StockTransfer Default(int to) => new(1, to);

    public sealed record Line(string Sku)
    {
        public const int MaxLength = 9;
    }
}

public record UrgentTransfer(int Source, int Goal) : StockTransfer(Source, Goal, true);

public record StockBatch<T>(string Name, params T[] Items);

public static class StockTransfers
{
    public static StockTransfer ByPosition(bool urgent) => new StockTransfer(1, 2, urgent);

    public static StockTransfer ByName() => new StockTransfer(Urgent: true, To: 2, From: 1);

    public static StockTransfer WithoutTheOptionalOne()
    {
        StockTransfer transfer = new(
            1,
            2);
        return transfer;
    }

    public static StockBatch<int> Batch() => new StockBatch<int>("numbers", 1, 2, 3);

    public static bool Read(StockTransfer transfer) => transfer.Urgent;
}

public static class StockTransferNames
{
    public static int Constant() => StockTransfer.MaxLines;

    public static int StaticMethod(string text) => Fixture.Lib.StockTransfer.CountLines(text) + StockTransfer.MaxLines;

    public static string NameOf() => nameof(StockTransfer) + nameof(StockTransfer.Urgent);

    public static int ConstantOfANestedType() => StockTransfer.Line.MaxLength;

    public static object ConstantAndNew() => (StockTransfer.MaxLines, new StockTransfer(1, 2));

    public static object ConstantAndImplicitNew()
    {
        StockTransfer[] all = [new(StockTransfer.MaxLines, 2)];
        return all;
    }

    public static object Factory() => StockTransfer.Default(2);

    public static Type TypeOf() => typeof(StockTransfer);
}
