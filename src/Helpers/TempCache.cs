namespace WhatsAppNative.Helpers;

/// <summary>
/// Message thumbnails, link cards, pasted and dropped pictures and group photos are copied to
/// %TEMP%\WAFluent while they are on screen. Nothing reads them after the app closes, so they go
/// with it, and what a crash left behind goes at the next start.
/// </summary>
public static class TempCache
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "WAFluent");

    /// <summary>The app is closing: nothing under here is needed again.</summary>
    public static void Clear()
    {
        try
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
        catch (IOException) { }                  // a viewer still holds one; the next start clears it
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Start-up: what a crash left behind, and only that. A day old, so a second copy of the app
    /// running alongside keeps the pictures it is showing.
    /// </summary>
    public static void ClearStale()
    {
        var before = DateTime.UtcNow - TimeSpan.FromDays(1);
        try
        {
            if (!Directory.Exists(Root)) return;
            foreach (var file in new DirectoryInfo(Root).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                try { if (file.LastWriteTimeUtc < before) file.Delete(); }
                catch (IOException) { }
            }
            foreach (var folder in new DirectoryInfo(Root).EnumerateDirectories())
            {
                try { if (!folder.EnumerateFileSystemInfos().Any()) folder.Delete(); }
                catch (IOException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
