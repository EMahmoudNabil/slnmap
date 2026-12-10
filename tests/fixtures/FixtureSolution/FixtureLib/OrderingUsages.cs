namespace Fixture.Lib.Ordering;

// find_usages fixture for references written where no member encloses them: a type's base list
// (a direct base, and a type argument of a base) and a primary constructor's parameter list. The
// request/handler/configuration/validator shapes are stand-ins declared here, so the fixture needs
// no package. Also: members that use a type without writing its name (S-030). The tests locate
// every line by its text, never by a hard-coded number.

public interface IRequest<TResponse>
{
}

public interface IRequestHandler<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    Task<TResponse> Handle(TRequest request, CancellationToken cancellationToken);
}

public interface IEntityTypeConfiguration<TEntity>
    where TEntity : class
{
}

public abstract class AbstractValidator<T>
{
}

public abstract class DbContext
{
}

public sealed class Order
{
    public int Id { get; set; }

    public decimal Total { get; set; }
}

public interface IAppDbContext
{
    IReadOnlyList<Order> Orders { get; }
}

public interface IClock
{
    DateTime UtcNow { get; }
}

public sealed record PlaceOrderResultDto(int OrderId);

// Base list only: nothing in this record's body names PlaceOrderResultDto.
public sealed record PlaceOrderCommand(int CustomerId)
    : IRequest<PlaceOrderResultDto>;

public sealed class PlaceOrderHandler
    : IRequestHandler<PlaceOrderCommand, PlaceOrderResultDto>
{
    public Task<PlaceOrderResultDto> Handle(PlaceOrderCommand request, CancellationToken cancellationToken) =>
        Task.FromResult(new PlaceOrderResultDto(request.CustomerId));
}

public sealed class PlaceOrderValidator
    : AbstractValidator<PlaceOrderCommand>
{
}

public sealed class OrderConfiguration
    : IEntityTypeConfiguration<Order>
{
}

// A type argument of a framework base, nested one level down.
public sealed class OrderBatchComparer
    : IComparer<IReadOnlyList<Order>>
{
    public int Compare(IReadOnlyList<Order>? x, IReadOnlyList<Order>? y) => 0;
}

public sealed class AppDbContext
    : DbContext, IAppDbContext
{
    public IReadOnlyList<Order> Orders { get; } = [];
}

// A qualified base name: the Inherits edge alone, never also a References edge.
public sealed class ReportingDbContext
    : Fixture.Lib.Ordering.DbContext
{
}

// A delegate's signature belongs to the delegate.
public delegate void OrderPlacedCallback(
    PlaceOrderResultDto result);

// Primary constructors: the parameter types are written nowhere else in these types.
public sealed class OrderExport(
    IAppDbContext context,
    IClock clock)
{
    public string Describe() => $"{context.Orders.Count} at {clock.UtcNow:O}";
}

public sealed record OrderStamp(
    int OrderId,
    IClock Clock);

public static class OrderReports
{
    public sealed class DailyOrderReport(
        IAppDbContext reportContext)
    {
        public int Count => reportContext.Orders.Count;
    }
}

// Uses Order only implicitly: no line of this class writes the name.
public static class OrderTotals
{
    public static decimal FirstTotal(IAppDbContext context)
    {
        var first = context.Orders[0];
        return first.Total;
    }

    public static decimal Sum(IAppDbContext context) => context.Orders.Sum(order => order.Total);

    public static IReadOnlyList<int> Ids(IAppDbContext context)
    {
        var ids = new List<int>();
        foreach (var order in context.Orders)
        {
            ids.Add(order.Id);
        }

        return ids;
    }

    public static Order Blank()
    {
        Order blank = new();
        return blank;
    }

    public static int Keep(Order order) => order.Id;

    public static int KeepBlank() => Keep(new());

    // Both: the implicit reference comes first, the written name later.
    public static decimal Latest(IAppDbContext context)
    {
        var latest = context.Orders[^1];
        Order copy = latest;
        return copy.Total;
    }
}
