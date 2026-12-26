using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Slnmap.Mcp;

/// <summary>
/// Runs <c>slnmap update</c> while the server keeps answering, once the changed files have been left alone for
/// a moment (<c>slnmap serve --auto-update</c>). A process of its own: it needs some hundred megabytes for some
/// seconds, and gives them back when it ends. Answers meanwhile come from the graph as it is, with the places
/// corrected and the changed lines named.
/// </summary>
internal sealed class BackgroundUpdate
{
    /// <summary>What it may need, with room left for the build or the tests that run at the same time.</summary>
    private const long MemoryNeeded = 1_500L * 1024 * 1024;

    private static readonly TimeSpan LongestRun = TimeSpan.FromMinutes(10);

    private readonly Func<CancellationToken, Task<(int ExitCode, string Error)>> _update;
    private readonly Func<long?> _freeMemory;
    private readonly TimeSpan _quiet;
    private readonly CancellationToken _stopping;
    private readonly Lock _gate = new();
    private Task _running = Task.CompletedTask;
    private string? _refusedFor;

    /// <param name="update">Runs one update and returns its exit code and what it wrote to stderr.</param>
    /// <param name="freeMemory">The free physical memory in bytes, null when the system does not say.</param>
    /// <param name="quiet">How long no changed file may have been written.</param>
    /// <param name="stopping">Signalled when the server stops.</param>
    public BackgroundUpdate(Func<CancellationToken, Task<(int ExitCode, string Error)>> update, Func<long?> freeMemory, TimeSpan quiet, CancellationToken stopping)
    {
        _update = update;
        _freeMemory = freeMemory;
        _quiet = quiet;
        _stopping = stopping;
    }

    /// <summary>For the database a server reads, with this program as the updater.</summary>
    public static BackgroundUpdate For(string databasePath, CancellationToken stopping) =>
        new(token => RunAsync(databasePath, token), FreeMemory, TimeSpan.FromSeconds(4), stopping);

    /// <summary>Why the last update could not be made ("X.csproj changed"); null when nothing stands in the way.</summary>
    public string? Refusal { get; private set; }

    /// <summary>The changes are left for later because the machine has little memory free.</summary>
    public bool IsPostponed { get; private set; }

    /// <summary>The update that runs now, or the last one.</summary>
    internal Task Running => _running;

    /// <summary>Called with what a tool call found. Returns at once.</summary>
    public void Consider(SourceChanges changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var files = changes.Files.Values.Where(static f => f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).ToList();
        lock (_gate)
        {
            if (files.Count == 0)
            {
                Refusal = null;
                _refusedFor = null;
                IsPostponed = false;
                return;
            }

            string state = StateOf(files);
            if (!_running.IsCompleted || state == _refusedFor)
            {
                return;
            }

            _running = Task.Run(() => WaitAndUpdateAsync(files, state), CancellationToken.None);
        }
    }

    private async Task WaitAndUpdateAsync(List<ChangedSource> files, string state)
    {
        try
        {
            while (files.Any(f => DateTime.UtcNow - File.GetLastWriteTimeUtc(f.Path) is var age && age >= TimeSpan.Zero && age < _quiet))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(500, _quiet.TotalMilliseconds)), _stopping).ConfigureAwait(false);
            }

            IsPostponed = _freeMemory() is { } free && free < MemoryNeeded;
            if (IsPostponed)
            {
                Console.Error.WriteLine("[slnmap] not updating the graph now: too little memory is free.");
                return;
            }

            var (exitCode, error) = await _update(_stopping).ConfigureAwait(false);
            lock (_gate)
            {
                Refusal = exitCode == 0 ? null : ReasonIn(error);
                _refusedFor = exitCode == 0 ? null : state;
            }
        }
        catch (OperationCanceledException)
        {
            // The server stops.
        }
        catch (Exception e)
        {
            // The graph stays as it is, and every answer says what changed since.
            Console.Error.WriteLine($"[slnmap] updating the graph failed: {e.Message}");
            lock (_gate)
            {
                Refusal = "the update failed";
                _refusedFor = state;
            }
        }
    }

    /// <summary>The files and when they were written: a refused state is not tried again, the next edit is.</summary>
    private static string StateOf(IEnumerable<ChangedSource> files) =>
        string.Join('|', files.Select(static f => string.Create(CultureInfo.InvariantCulture, $"{f.Path}*{File.GetLastWriteTimeUtc(f.Path).Ticks}")).Order(StringComparer.Ordinal));

    /// <summary>"Not updated: X changed." -> "X changed"</summary>
    internal static string ReasonIn(string error)
    {
        const string start = "Not updated: ";
        string line = error.Split('\n').Select(static l => l.Trim()).FirstOrDefault(static l => l.Contains(start, StringComparison.Ordinal)) ?? "the update failed";
        int at = line.IndexOf(start, StringComparison.Ordinal);
        return (at < 0 ? line : line[(at + start.Length)..]).TrimEnd('.');
    }

    private static async Task<(int ExitCode, string Error)> RunAsync(string databasePath, CancellationToken cancellationToken)
    {
        // The tool's own executable, or "dotnet slnmap.dll".
        string program = Environment.ProcessPath ?? "slnmap";
        var start = new ProcessStartInfo(program)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true, // This process's stdout is the protocol.
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.Environment["NO_COLOR"] = "1";
        if (Path.GetFileNameWithoutExtension(program).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
        }

        start.ArgumentList.Add("update");
        start.ArgumentList.Add("--db");
        start.ArgumentList.Add(databasePath);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("the process did not start");
        process.StandardInput.Close();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(LongestRun);
        try
        {
            try
            {
                process.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // It has ended already, or the system does not allow it.
            }

            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            string error = await process.StandardError.ReadToEndAsync(limit.Token).ConfigureAwait(false);
            await output.ConfigureAwait(false);
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            return (process.ExitCode, error);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
    }

    private static long? FreeMemory()
    {
        if (OperatingSystem.IsWindows())
        {
            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            return GlobalMemoryStatusEx(ref status) ? (long)status.AvailablePhysical : null;
        }

        if (!File.Exists("/proc/meminfo"))
        {
            return null;
        }

        string? line = File.ReadLines("/proc/meminfo").FirstOrDefault(static l => l.StartsWith("MemAvailable:", StringComparison.Ordinal));
        return line?.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, var kilobytes, ..] && long.TryParse(kilobytes, CultureInfo.InvariantCulture, out long free) ? free * 1024 : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint Load;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
