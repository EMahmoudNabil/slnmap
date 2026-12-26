namespace Fixture.Lib;

/// <summary>Every way to change a property, each in its own method, next to the ways to only read it.</summary>
public record Ticket
{
    public string Status { get; set; } = "open";

    public string Title { get; set; } = "";

    public int Count { get; set; }

    public List<string> Notes { get; set; } = [];

    public TimeSpan Spent { get; set; }
}

public record TicketKey(int Number, string Prefix);

public sealed class TicketSetters
{
    public TicketSetters SetProperty<T>(Func<Ticket, T> property, T value) => this;
}

public static class TicketStore
{
    public static IQueryable<Ticket> Tickets { get; set; } = Array.Empty<Ticket>().AsQueryable();

    public static int ExecuteDelete(this IQueryable<Ticket> tickets) => tickets.Count();
}

public static class PropertyWriters
{
    public static void Assign(Ticket ticket) => ticket.Status = "closed";

    public static Ticket Create() => new() { Status = "new" };

    public static Ticket Copy(Ticket ticket) => ticket with { Status = "copy" };

    public static void Append(Ticket ticket) => (ticket.Status) += "!";

    public static void Deconstruct(Ticket ticket) => (ticket.Status, ticket.Count) = ("both", 2);

    public static void Bulk(TicketSetters setters) => setters.SetProperty(t => t.Status, "bulk");

    public static void Increment(Ticket ticket) => ticket.Count++;

    public static void AddNote(Ticket ticket) => ticket.Notes.Add("note");

    public static void ClearNotes(Ticket? ticket) => ticket?.Notes.Clear();

    public static TicketKey Renumber(TicketKey key) => key with { Number = 2 };

    public static int DeleteClosed() => TicketStore.Tickets.Where(t => t.Status == "closed").ExecuteDelete();
}

public static class PropertyReaders
{
    public static bool Compare(Ticket ticket) => ticket.Status == "closed";

    public static string Copy(Ticket ticket)
    {
        string status = ticket.Status;
        return status;
    }

    public static string CutTitle(Ticket ticket) => ticket.Title.Remove(0, 1);

    public static TimeSpan AddTime(Ticket ticket) => ticket.Spent.Add(TimeSpan.FromHours(1));

    public static int CountNotes(Ticket ticket) => ticket.Notes.Count + ticket.Count;

    public static List<Ticket> Closed() => TicketStore.Tickets.Where(t => t.Status == "closed").ToList();
}
