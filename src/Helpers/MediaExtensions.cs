using Microsoft.Win32;
using Windows.Management.Deployment;

namespace WhatsAppNative.Helpers;

/// <summary>
/// Microsoft's Web Media Extensions: the Store package that gives Media Foundation an Ogg source,
/// which is what lets Windows open a WhatsApp voice note at all. Without it every note is decoded
/// here first (see AudioPlayback), so Settings offers it — and says nothing where it is installed.
/// </summary>
public static class MediaExtensions
{
    private const string Family = "Microsoft.WebMediaExtensions";

    private static Task<bool>? _asked;

    /// <summary>
    /// Whether the package is installed, asked once and kept. It runs on a pool thread and is
    /// warmed at start (<see cref="Warm"/>): enumerating this user's packages costs 50-70 ms the
    /// first time and about 5 ms after, which is not a stall to spend opening a page.
    ///
    /// The packages installed for this user answer it, which an unpackaged app may look at; where
    /// that query is refused, the registry that lists the same packages is read instead. Unknown
    /// counts as missing: a paragraph nobody needs costs a paragraph, while missing advice costs a
    /// second on every note's first play.
    /// </summary>
    public static Task<bool> Asked => _asked ??= Task.Run(InstalledNow);

    /// <summary>Starts asking before anything needs the answer, so Settings finds it already there.</summary>
    public static void Warm() => _ = Asked;

    private static bool InstalledNow()
    {
        try
        {
            var manager = new PackageManager();
            // FindPackages() without a user needs rights this app hasn't; the current user is fair game.
            if (manager.FindPackagesForUser("").Any(p => p.Id.Name.Equals(Family, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        catch (Exception ex)
        {
            AppLog.Write("asking Windows whether Web Media Extensions is installed failed", ex);
        }
        return InRegistry();
    }

    /// <summary>
    /// The same packages, as Windows keeps them: HKCU carries the ones installed for this user,
    /// HKLM those provisioned for everyone.
    /// </summary>
    private static bool InRegistry()
    {
        const string repository =
            @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            try
            {
                using var key = RegistryKey.OpenBaseKey(hive, RegistryView.Default).OpenSubKey(repository);
                if (key?.GetSubKeyNames().Any(name => name.StartsWith(Family + "_", StringComparison.OrdinalIgnoreCase)) == true)
                    return true;
            }
            catch (Exception ex)
            {
                AppLog.Write("reading the installed packages from the registry failed", ex);
            }
        }
        return false;
    }
}
