using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhatsAppNative.Helpers;
using WhatsAppNative.Services;

namespace WhatsAppNative;

/// <summary>
/// Settings › About: which version this copy is, what the fork has published since, the notes of
/// what changed, and the update itself — downloaded and installed from here, so a new version no
/// longer means going to GitHub for it (Services/Updater.cs, Helpers/Markdown.cs).
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>What the last check found. Null until one answers.</summary>
    private UpdateCheck? _update;

    /// <summary>One check or download at a time: the buttons wait while one is running.</summary>
    private bool _updating;

    /// <summary>How often the app asks on its own; the button always asks now.</summary>
    private static readonly TimeSpan CheckEvery = TimeSpan.FromHours(6);

    private void SetupUpdates()
    {
        UpdateVersionText.Text = Helpers.Loc.T("settings.about.version", Updater.CurrentVersionText);
        ApplyUpdate(null);

        // The check the app makes by itself waits for the window to be up: the link screen, the chats
        // and their pictures come first, and nobody is waiting for this one. A failure is written to
        // the log and says nothing on screen — a laptop with no network is not news.
        Root.Loaded += (_, _) =>
        {
            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - _ui.UpdatesCheckedAt < CheckEvery.TotalSeconds) return;
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(8);
            timer.IsRepeating = false;
            timer.Tick += async (_, _) => await CheckForUpdatesAsync(manual: false);
            timer.Start();
        };
        SetupUpdateSelfTest();
    }

    /// <summary>
    /// WAFLUENT_SELFTEST=update: the update flow on a fabricated release, so it can be tried
    /// without waiting for a real one. Settings › About shows what a waiting update looks like —
    /// the install button, the dot on the Settings rail, the status line, the release-notes
    /// card — with the About expander opened and scrolled into view, and the notes dialog opens
    /// once on its own; the buttons keep working afterwards. The release carries no installer,
    /// so the dialog only reads: nothing is downloaded and nothing runs. The automatic check
    /// stands down for the run (its timestamp is touched now, in memory only, before the window
    /// loads), so the fabricated state is what the page shows; the manual button still asks
    /// GitHub for real and replaces it with the real answer.
    /// </summary>
    private void SetupUpdateSelfTest()
    {
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") != "update") return;
        _ui.UpdatesCheckedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        // One patch above this copy: the state a real check would find when one is waiting.
        var version = new Version(Updater.CurrentVersion.Major, Updater.CurrentVersion.Minor, Math.Max(0, Updater.CurrentVersion.Build) + 1);
        var release = new Release
        {
            Tag = $"v{version}",
            Version = version,
            Title = $"WAFluent {version.ToString(3)} (self-test)",
            Notes = "A fabricated release, made up for trying the update flow.\n\n"
                + "- A sample change\n- Another sample change, with **bold** text\n\n"
                + "No installer is attached, so the dialog only reads: nothing is downloaded and nothing runs.",
            PublishedAt = DateTimeOffset.UtcNow,
        };
        Root.Loaded += async (_, _) =>
        {
            _update = new UpdateCheck { Newer = new[] { release }, Latest = release };
            ApplyUpdate(_update);
            await Task.Delay(2000);
            // The Settings page, and within it the About expander, opened and brought into view.
            Nav.SelectedItem = Nav.MenuItems.Concat(Nav.FooterMenuItems).OfType<NavigationViewItem>()
                .First(item => item.Tag as string == "Settings");
            await Task.Delay(1200);
            AboutExpander.IsExpanded = true;
            AboutExpander.StartBringIntoView();
            await Task.Delay(1500);
            await ShowNotesAsync(new[] { release }, install: true);
        };
    }

    /// <summary>
    /// What Settings › About shows after a check: the update button and the dot on the rail when
    /// something is waiting, and the line that says which. Everything hidden until an answer comes
    /// keeps the section quiet on a fork that has published nothing yet.
    /// </summary>
    private void ApplyUpdate(UpdateCheck? check)
    {
        var newest = check is { Newer.Count: > 0 } ? check.Newer[0] : null;
        InstallUpdateButton.Visibility = Helpers.Ui.Visible(newest is not null);
        if (newest is not null) InstallUpdateButton.Content = Helpers.Loc.T("settings.about.update", newest.VersionText);
        ReleaseNotesCard.Visibility = Helpers.Ui.Visible(check?.Latest is not null);
        // A dot on Settings, where the version lives: an update waiting is worth noticing without
        // opening the panel to find out.
        SettingsNavItem.InfoBadge = newest is null ? null : new InfoBadge();
        SetUpdateStatus(check switch
        {
            null => "",
            { Newer.Count: > 0 } => Helpers.Loc.T("settings.about.available", newest!.VersionText),
            { Latest: null } => Helpers.Loc.T("settings.about.noReleases"),
            _ => Helpers.Loc.T("settings.about.upToDate"),
        });
    }

    /// <summary>
    /// The line under the update buttons. Collapsed while empty, so the section reserves no gap for
    /// it, and sitting below the buttons, so an answer growing in shifts nothing above it.
    /// </summary>
    private void SetUpdateStatus(string text)
    {
        UpdateStatusText.Text = text;
        UpdateStatusText.Visibility = Helpers.Ui.NotEmpty(text);
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) => await CheckForUpdatesAsync(manual: true);

    /// <summary>
    /// Asks GitHub what this fork has published and shows the answer. <paramref name="manual"/> is
    /// the button: a failure it caused is the user's to read, where the check the app makes by
    /// itself keeps quiet about one.
    /// </summary>
    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_updating) return;
        _updating = true;
        CheckUpdatesButton.IsEnabled = false;
        if (manual) SetUpdateStatus(Helpers.Loc.T("settings.about.checking"));
        try
        {
            var check = await Updater.CheckAsync();
            _update = check;
            _ui.UpdatesCheckedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            _ui.Save();
            ApplyUpdate(check);
        }
        catch (Exception e)
        {
            Helpers.AppLog.Write("update: the check failed", e);
            if (manual) SetUpdateStatus(Helpers.Loc.T("settings.about.failed", e.Message));
        }
        finally
        {
            _updating = false;
            CheckUpdatesButton.IsEnabled = true;
        }
    }

    /// <summary>Settings › About › Update: what changed, then the installer.</summary>
    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_update is not { Newer.Count: > 0 } check) return;
        await ShowNotesAsync(check.Newer, install: true);
    }

    /// <summary>Settings › About › Release notes: what the newest release says, whether or not it is newer than this copy.</summary>
    private async void ReleaseNotes_Click(object sender, RoutedEventArgs e)
    {
        Release[] releases = _update is { Newer.Count: > 0 } check
            ? [.. check.Newer]
            : _update?.Latest is { } latest ? [latest] : [];
        if (releases.Length == 0) return;
        await ShowNotesAsync(releases, install: _update?.UpdateAvailable == true);
    }

    /// <summary>Settings › About › Source code: the fork's repository on GitHub (Services/Updater.cs).</summary>
    private async void SourceCode_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await Windows.System.Launcher.LaunchUriAsync(new Uri(Updater.SourcePage));
        }
        catch (Exception ex)
        {
            Helpers.AppLog.Write("opening the source code page failed", ex);
            ShowToast(false, Helpers.Loc.T("text.couldntOpenLink", ex.Message));
        }
    }

    /// <summary>
    /// The notes of these releases, newest first, as the release workflow wrote them
    /// (Helpers/Markdown.cs), and — when there is something to install — the button that does it.
    /// </summary>
    private async Task ShowNotesAsync(IReadOnlyList<Release> releases, bool install)
    {
        var newest = releases[0];
        var notes = new RichTextBlock { TextWrapping = TextWrapping.Wrap };
        Markdown.Fill(notes, string.Join("\n\n", releases.Select(release => $"## {release.Title}\n\n{release.Notes}")));

        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = Helpers.Loc.T("update.title", newest.VersionText),
            Content = new ScrollViewer
            {
                MaxHeight = 380,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = notes,
            },
            CloseButtonText = Helpers.Loc.T("update.later"),
            DefaultButton = ContentDialogButton.Primary,
        };
        // A release with no installer attached can still be read about; there would be nothing to run,
        // and a dialog with no primary button has nothing to make the Enter key do.
        if (install && newest.InstallerUrl is not null) dialog.PrimaryButtonText = Helpers.Loc.T("update.install");
        else dialog.DefaultButton = ContentDialogButton.Close;
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await InstallAsync(newest);
    }

    /// <summary>
    /// Downloads the release's installer, then hands the rest to it: the app closes so its own files
    /// can be replaced, and the installer opens it again when they are (tools/installer.iss). A
    /// download that fails or is cancelled changes nothing, and one already made is kept, so a
    /// second try does not start from zero.
    /// </summary>
    private async Task InstallAsync(Release release)
    {
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Value = 0 };
        var status = new TextBlock { Text = Helpers.Loc.T("update.downloading", release.VersionText), TextWrapping = TextWrapping.Wrap };
        var content = new StackPanel { Spacing = 12, MinWidth = 320 };
        content.Children.Add(status);
        content.Children.Add(bar);

        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = Helpers.Loc.T("update.title", release.VersionText),
            Content = content,
            CloseButtonText = Helpers.Loc.T("text.cancel"),
            DefaultButton = ContentDialogButton.None,
        };

        using var cancel = new CancellationTokenSource();
        var progress = new Progress<double>(fraction =>
        {
            bar.Value = fraction;
            status.Text = Helpers.Loc.T("update.downloadingPercent", release.VersionText, (int)Math.Round(fraction * 100));
        });

        string? installer = null;
        Exception? failure = null;
        var work = Task.Run(async () =>
        {
            try { installer = await Updater.DownloadAsync(release, progress, cancel.Token); }
            catch (Exception e) { failure = e; }
        });

        var shown = dialog.ShowAsync();
        // The bar fills while the dialog is open; when the download is done the dialog closes itself.
        _ = work.ContinueWith(_ => DispatcherQueue.TryEnqueue(() =>
        {
            try { dialog.Hide(); } catch (Exception) { /* not on screen any more */ }
        }), TaskScheduler.Default);
        await shown;
        cancel.Cancel();   // Cancel: whatever was still coming is not wanted
        await work;

        if (failure is OperationCanceledException) return;   // the dialog's Cancel, or the app closing
        if (failure is not null)
        {
            Helpers.AppLog.Write($"update: downloading {release.Tag} failed", failure);
            await ExplainAsync(Helpers.Loc.T("update.title", release.VersionText), Helpers.Loc.T("update.failed", failure.Message));
            return;
        }
        if (installer is null) return;
        StartUpdate(installer);
    }

    /// <summary>
    /// Runs the downloaded installer and gets out of its way: the files it replaces are the ones this
    /// app is running from, the core's included. The installer's own [Run] entry opens the app again
    /// once the new version is in place, which is why this one only has to end.
    /// </summary>
    private void StartUpdate(string installer)
    {
        try
        {
            Updater.RunInstaller(installer);
        }
        catch (Exception e)
        {
            Helpers.AppLog.Write("update: the installer didn't start", e);
            SetUpdateStatus(Helpers.Loc.T("update.failed", e.Message));
            return;
        }
        _quitting = true;   // X must close, not hide to the tray, or its files stay in use
        _core?.Dispose();   // and the core goes with it: its own exe is replaced too
        Helpers.NativeAudit.Hit("tray.dispose");
        _tray?.Dispose();
        _tray = null;
        Close();
    }

    /// <summary>A dialog that only says why something didn't work.</summary>
    private async Task ExplainAsync(string title, string body)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = title,
            Content = new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = Helpers.Loc.T("text.close"),
            DefaultButton = ContentDialogButton.Close,
        };
        await dialog.ShowAsync();
    }
}

