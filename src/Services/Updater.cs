using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using WhatsAppNative.Helpers;

namespace WhatsAppNative.Services;

/// <summary>
/// One release of this fork, as GitHub lists it: the version its tag names, the notes the release
/// workflow wrote (a Markdown document, see <see cref="Helpers.Markdown"/>), and the installer
/// attached to it.
/// </summary>
public sealed class Release
{
    /// <summary>The tag, "v0.2.0".</summary>
    public required string Tag { get; init; }

    /// <summary>The number the tag carries, which is what decides whether it is newer than this copy.</summary>
    public required Version Version { get; init; }

    /// <summary>The release's title ("WAFluent 0.2.0").</summary>
    public required string Title { get; init; }

    /// <summary>The release notes: how to install, then the commits since the release before it.</summary>
    public required string Notes { get; init; }

    public required DateTimeOffset PublishedAt { get; init; }

    /// <summary>The setup.exe attached to the release (null for a release that carries no build).</summary>
    public string? InstallerUrl { get; init; }
    public string? InstallerName { get; init; }

    /// <summary>What the installer weighs, so a half-finished download is never run.</summary>
    public long InstallerSize { get; init; }

    /// <summary>The installer's SHA-256, published beside it since 0.2.0 (null for older releases).</summary>
    public string? ChecksumUrl { get; init; }

    /// <summary>The version as people read it: "0.2.0", out of the tag's number.</summary>
    public string VersionText => Version.ToString(3);
}

/// <summary>What a check found: every release newer than this copy, newest first.</summary>
public sealed class UpdateCheck
{
    public required IReadOnlyList<Release> Newer { get; init; }

    /// <summary>The newest release of all — the one "release notes" shows when there is nothing to install.</summary>
    public Release? Latest { get; init; }

    public bool UpdateAvailable => Newer.Count > 0;
}

/// <summary>
/// Updating from the fork's own releases (docs/fork.md): the app asks GitHub what has been published,
/// compares the newest tag with the version it was built as, and — when told to — downloads the
/// installer the release workflow attached and runs it, so a new version arrives without going to
/// GitHub for it.
///
/// Only this repository is consulted (<see cref="Repository"/>): upstream's releases are its own
/// builds, and their numbers say nothing about this fork's.
/// </summary>
public static class Updater
{
    /// <summary>
    /// The fork updates come from. A release is what <c>tools\release.ps1</c> tags here, and the
    /// installer attached to it is the one this app runs. WAFLUENT_UPDATE_REPO points the check at
    /// another repository without a build for it (the parent fork's, say, or a test one) — the same
    /// kind of hook as WAFLUENT_DATA_DIR, and nothing sets it by accident.
    /// </summary>
    public static string Repository { get; } =
        Environment.GetEnvironmentVariable("WAFLUENT_UPDATE_REPO") is { Length: > 0 } other ? other : "theduardomaciel/WAFluent";

    public static string ReleasesPage => $"https://github.com/{Repository}/releases";

    /// <summary>The fork's repository page (Settings › About › Source code).</summary>
    public static string SourcePage => $"https://github.com/{Repository}";

    private static string Api => $"https://api.github.com/repos/{Repository}/releases?per_page=30";

    /// <summary>The version this copy reports: the one it was built with (-p:Version=0.2.0 in a release).</summary>
    public static string CurrentVersionText { get; } = ReadVersionText();

    public static Version CurrentVersion { get; } = Version.TryParse(CurrentVersionText, out var version) ? version : new(0, 0, 0);

    /// <summary>
    /// One client for both the API and the installer: a download of a hundred megabytes is given ten
    /// minutes, which is a slow line and then some, and it is cancelled when the dialog is closed.
    /// </summary>
    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        // GitHub asks every request to say who is making it, and this is what it is told.
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"WAFluent/{CurrentVersionText}");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }

    /// <summary>
    /// Asks GitHub what this fork has published (nothing is cached: the point of the button is the
    /// answer now). Throws with something worth showing when the request cannot be made or answered.
    /// </summary>
    public static async Task<UpdateCheck> CheckAsync(CancellationToken cancel = default)
    {
        var releases = await FetchAsync(cancel).ConfigureAwait(false);
        return new UpdateCheck
        {
            Latest = releases.Count > 0 ? releases[0] : null,
            Newer = releases.Where(release => release.Version > CurrentVersion).ToArray(),
        };
    }

    /// <summary>Every numbered, finished release, newest first. A draft or a pre-release is never offered.</summary>
    private static async Task<IReadOnlyList<Release>> FetchAsync(CancellationToken cancel)
    {
        using var response = await Http.GetAsync(Api, cancel).ConfigureAwait(false);
        // Nothing published yet is an answer, not a failure: a fork that has just been cut has no releases.
        if (response.StatusCode == HttpStatusCode.NotFound) return [];
        if (response.StatusCode is HttpStatusCode.Forbidden or (HttpStatusCode)429)
            throw new InvalidOperationException(Helpers.Loc.T("update.rateLimited"));
        response.EnsureSuccessStatusCode();

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false));
        var releases = new List<Release>();
        foreach (var item in json.RootElement.EnumerateArray())
        {
            if (Bool(item, "draft") || Bool(item, "prerelease")) continue;
            var tag = Str(item, "tag_name");
            if (!TryVersion(tag, out var version)) continue;   // "nightly" and the like are not releases of the app

            var name = Str(item, "name") is { Length: > 0 } title ? title : tag;
            // The installer and the checksum beside it, in whichever order GitHub lists them.
            var assets = new List<(string Name, string Url, long Size)>();
            foreach (var asset in Array(item, "assets"))
                assets.Add((Str(asset, "name"), Str(asset, "browser_download_url"),
                    asset.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytes) ? bytes : 0));

            var installer = assets.FirstOrDefault(asset => asset.Name.EndsWith("-setup.exe", StringComparison.OrdinalIgnoreCase));
            var checksum = installer.Name is null ? default
                : assets.FirstOrDefault(asset => asset.Name.Equals(installer.Name + ".sha256", StringComparison.OrdinalIgnoreCase));

            releases.Add(new Release
            {
                Tag = tag,
                Version = version,
                Title = name,
                Notes = Str(item, "body").Trim(),
                PublishedAt = DateTimeOffset.TryParse(Str(item, "published_at"), out var published) ? published : DateTimeOffset.MinValue,
                InstallerUrl = string.IsNullOrEmpty(installer.Url) ? null : installer.Url,
                InstallerName = string.IsNullOrEmpty(installer.Name) ? null : installer.Name,
                InstallerSize = installer.Size,
                ChecksumUrl = string.IsNullOrEmpty(checksum.Url) ? null : checksum.Url,
            });
        }
        // By the number, not by when they were published: a hotfix tagged before the release it fixes is still newer.
        return releases.OrderByDescending(release => release.Version).ToArray();
    }

    /// <summary>
    /// The release's installer, downloaded to %LOCALAPPDATA%\WAFluent\updates and checked against the
    /// size GitHub gave for it (and its SHA-256, where the release published one). A copy already
    /// there is reused rather than fetched again: an update cancelled half way, or one whose install
    /// failed, does not start from zero. Only the newest installer is kept.
    /// </summary>
    public static async Task<string> DownloadAsync(Release release, IProgress<double>? progress = null, CancellationToken cancel = default)
    {
        if (release.InstallerUrl is not { } url || release.InstallerName is not { } fileName)
            throw new InvalidOperationException(Helpers.Loc.T("update.noInstaller", release.VersionText));

        var folder = Path.Combine(CoreClient.DataDirectory, "updates");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, fileName);
        if (File.Exists(path) && (release.InstallerSize <= 0 || new FileInfo(path).Length == release.InstallerSize)
                               && await MatchesAsync(path, release, cancel).ConfigureAwait(false))
        {
            progress?.Report(1);
            return path;
        }

        // .part while it is being written, so a file that half exists is never mistaken for one that is whole.
        var part = path + ".part";
        try
        {
            using (var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength ?? release.InstallerSize;
                await using var source = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
                await using var sink = File.Create(part);
                var buffer = new byte[81920];
                long read = 0;
                var whole = -1;
                while (true)
                {
                    var count = await source.ReadAsync(buffer, cancel).ConfigureAwait(false);
                    if (count == 0) break;
                    await sink.WriteAsync(buffer.AsMemory(0, count), cancel).ConfigureAwait(false);
                    read += count;
                    if (total <= 0) continue;
                    var percent = (int)(read * 100 / total);
                    if (percent == whole) continue;   // the bar moves by the percent, not by the chunk
                    whole = percent;
                    progress?.Report((double)read / total);
                }
            }

            if (release.InstallerSize > 0 && new FileInfo(part).Length != release.InstallerSize)
                throw new InvalidOperationException(Helpers.Loc.T("update.incomplete", release.VersionText));
            if (!await MatchesAsync(part, release, cancel).ConfigureAwait(false))
                throw new InvalidOperationException(Helpers.Loc.T("update.checksum", release.VersionText));
            File.Move(part, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(part)) File.Delete(part);
        }

        // The installer before this one, and anything a run killed half way left behind: only the
        // download this update is about stays.
        foreach (var pattern in new[] { "*.exe", "*.part" })
            foreach (var stray in Directory.EnumerateFiles(folder, pattern))
                if (!stray.Equals(path, StringComparison.OrdinalIgnoreCase))
                    try { File.Delete(stray); } catch (IOException) { }   // one this update is not using

        progress?.Report(1);
        return path;
    }

    /// <summary>
    /// Whether the file is the one the release published. Older releases carry no checksum, and a
    /// checksum that cannot be fetched is not a reason to refuse an update whose size matches.
    /// </summary>
    private static async Task<bool> MatchesAsync(string path, Release release, CancellationToken cancel)
    {
        if (release.ChecksumUrl is not { } url) return true;
        string published;
        try
        {
            published = (await Http.GetStringAsync(url, cancel).ConfigureAwait(false)).Trim();
        }
        catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !cancel.IsCancellationRequested))
        {
            // A slow answer, not a cancelled one: the size still had to match, and an update is not
            // refused for want of a file GitHub kept.
            AppLog.Write($"update: no checksum to check {release.Tag} against", e);
            return true;
        }
        var expected = published.Trim('\uFEFF', ' ', '\t', '\r', '\n').Split(' ', '\t', '\n')[0];
        if (expected.Length != 64) return true;   // not a SHA-256: nothing to compare
        await using var file = File.OpenRead(path);
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(file, cancel).ConfigureAwait(false));
        return actual.Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Runs the downloaded installer. /SILENT leaves it a progress window and no questions,
    /// /CLOSEAPPLICATIONS with /FORCECLOSEAPPLICATIONS gets this app out of its own way should it
    /// still be open, and /NORESTARTAPPLICATIONS leaves the restarting to the installer's own [Run]
    /// entry, which brings the app back when the files are in place (tools/installer.iss). The
    /// caller closes the app as soon as this returns.
    /// </summary>
    public static void RunInstaller(string path) =>
        Process.Start(new ProcessStartInfo(path)
        {
            UseShellExecute = true,
            Arguments = "/SILENT /CLOSEAPPLICATIONS /FORCECLOSEAPPLICATIONS /NORESTARTAPPLICATIONS",
        });

    /// <summary>The version this app was built as, without the commit the SDK appends ("0.2.0+3d6e7c7").</summary>
    private static string ReadVersionText()
    {
        var text = typeof(Updater).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(text)) text = typeof(Updater).Assembly.GetName().Version?.ToString(3);
        if (string.IsNullOrWhiteSpace(text)) text = "0.0.0";
        return text.Split('+')[0].Trim();
    }

    /// <summary>"v0.2.0" and "0.2.0" both name 0.2.0; anything else names nothing.</summary>
    private static bool TryVersion(string tag, out Version version)
    {
        var text = tag.Trim().TrimStart('v', 'V');
        // A tag may carry a suffix (v0.2.0-rc1) that says nothing this app compares.
        var suffix = text.IndexOfAny(['-', '+']);
        if (suffix > 0) text = text[..suffix];
        if (Version.TryParse(text, out var parsed) && parsed is not null)
        {
            version = parsed;
            return true;
        }
        version = new Version(0, 0, 0);
        return false;
    }

    private static string Str(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static bool Bool(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>The elements of an array property, or none when it is missing or isn't one.</summary>
    private static IEnumerable<JsonElement> Array(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array) yield break;
        foreach (var element in value.EnumerateArray()) yield return element;
    }
}
