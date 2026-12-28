using System.Collections.Concurrent;

namespace WhatsAppNative.Helpers;

/// <summary>
/// Counts of the places that touch a native object by hand — an AddRef/Release done in code, a
/// WinRT stream disposed, a vtable called through a function pointer, a GDI or shell handle
/// destroyed. The self-test reads these to say which of them a scenario actually ran (the report
/// prints them), which is where an audit of "who releases a reference twice" has to start: a
/// path that never runs cannot be the one corrupting the heap. One dictionary increment a call.
/// </summary>
public static class NativeAudit
{
    private static readonly ConcurrentDictionary<string, int> Counts = new();

    /// <summary>Records that this site ran, once.</summary>
    public static void Hit(string site) => Counts.AddOrUpdate(site, 1, (_, n) => n + 1);

    /// <summary>Every site and how many times it ran, busiest first.</summary>
    public static List<string> Lines()
    {
        var lines = new List<string>();
        foreach (var (site, n) in Counts.OrderByDescending(k => k.Value))
            lines.Add($"  {site}: {n}");
        return lines;
    }
}
