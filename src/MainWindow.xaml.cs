using System.Runtime.InteropServices;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;
using WhatsAppNative.Helpers;
using WhatsAppNative.Models;
using WhatsAppNative.Services;
using WhatsAppNative.ViewModels;

namespace WhatsAppNative;

public sealed partial class MainWindow : Window
{
    private readonly CoreClient? _core;

    public MainViewModel ViewModel { get; }

    public MainWindow()
    {
        // Live WhatsApp unless `--sample` asks for placeholder data. A missing core is an error,
        // never a silent switch to sample data (that looked like a lost login).
        var sample = Environment.GetCommandLineArgs().Contains("--sample");
        if (!sample) _core = new CoreClient(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
        ViewModel = new MainViewModel(_core) { Linked = _ui.Linked };
        ViewModel.LinkedChanged += () =>
        {
            _ui.Linked = ViewModel.Linked;
            // Unlinked (here or from the phone): the favourite chats, which are phone numbers, go too.
            if (!ViewModel.Linked)
            {
                _ui.Favourites.Clear();
                _ui.FavouritesMerged = false;   // a new link starts from the phone's list again
            }
            _ui.Save();
        };
        Helpers.Ui.IMessage = true;   // the round bubbles (classic ones were a setting once)
        Helpers.Format.Use24Hour = _ui.Use24Hour;   // before any bubble is drawn
#if DEBUG
        // WAFLUENT_BUBBLES=classic|imessage previews a style without changing your settings.
        var style = Environment.GetEnvironmentVariable("WAFLUENT_BUBBLES");
        if (style is "classic" or "imessage") Helpers.Ui.IMessage = style == "imessage";
#endif

        InitializeComponent();
        SetupSwipe();
        EmojiData.Warm();
        Helpers.MediaExtensions.Warm();   // asked now, so Settings › Voice messages never waits for it
        SetupChatListPane();
        BuildQuickReactionSlots();
        SetupChatMenus();
        SetupInfoPanel();
        SetupTheme();
        SetupLanguage();
        SetupTray();
        SetupBubbleMotion();
        SetupStickers();
        SetupDownloads();
        SetupExpanderChevrons();
        SetupUpdates();
        SystemAccentSwitch.IsOn = _ui.UseSystemAccent;
        ColouredNamesSwitch.IsOn = _ui.ColouredNames;
        SmoothScrollSwitch.IsOn = _ui.SmoothScroll;
        StickerHoverSwitch.IsOn = _ui.StickersOnHover;
        Controls.StickerView.AnimateOnHover = _ui.StickersOnHover;
        SmoothScroll.Enabled = _ui.SmoothScroll;
        FollowMotionSetting();
        WatchMotionSetting();
        Helpers.AppColors.Changed += RefreshTheme;
        ApplyDeveloperMode();

        SystemBackdrop = new MicaBackdrop { Kind = MicaKind.Base };
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        ApplyThemeArgument();
        WindowHelper.ApplyCaptionColors(this, Root.ActualTheme);
        Root.ActualThemeChanged += (_, _) => WindowHelper.ApplyCaptionColors(this, Root.ActualTheme);

        WindowHelper.SetMinimumSize(this, 760, 500);
        RestoreWindowPlacement();

        // x:Bind fills the list on Loading, so the initial selection has to wait until then.
        ChatList.Loaded += (_, _) => ChatList.SelectedItem = ViewModel.SelectedChat;
        Messages.Loaded += (_, _) => ScrollToStart();
        ViewModel.ConversationChanged += ScrollToStart;
        ViewModel.MessageArrived += m =>
        {
            // Follow new messages only when you're already at the bottom, not while reading older ones.
            if (m.IsOutgoing || MessagesScroller.ScrollableHeight - MessagesScroller.VerticalOffset < 160) ScrollToBottom();
            else if (!m.IsOutgoing) { _missedWhileUp++; UpdateJumpDown(); }   // count it on the jump button
        };
        Controls.VoicePlayer.PictureFor = ViewModel.VoicePicture;
        Controls.LinkText.MentionClicked = OpenMention;
        // Album tiles open their item like a single photo or video, and have its menu.
        Controls.AlbumGrid.Open = (item, tile) =>
        {
            if (ViewModel.IsSelecting) return;
            if (item.Kind == MessageKind.Video) WhenDownloaded(item, _ => OpenVideo(item, tile));
            else if (item.MediaPath is { } path && File.Exists(path)) OpenViewer(item, tile);
        };
        Controls.AlbumGrid.Menu = (item, tile, e) => Message_ContextRequested(tile, e);
        Controls.AlbumGrid.DragOut = Media_DragStarting;
        Controls.AlbumGrid.Expand = OpenAlbum;
        ViewModel.ChatOpened += chat => ChatList.SelectedItem = chat;
        // Open a chat and start typing: the composer takes focus (after the chat has drawn).
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ViewModel.SelectedChat)) _missedWhileUp = 0;
            if (e.PropertyName == nameof(ViewModel.SelectedChat) && ViewModel.SelectedChat is not null)
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => ComposerBox.Focus(FocusState.Programmatic));
        };
        // Online while the window is in front, like WhatsApp Desktop.
        Activated += (_, e) =>
        {
            _windowActive = e.WindowActivationState != WindowActivationState.Deactivated;
            ViewModel.SetPresence(_windowActive);
            // A sticker nobody can see isn't animated: behind another window, minimized or in the
            // tray, its ticker stops and its workers park on the frame they already have.
            AnimatedWebp.SetAwake(_windowActive && !_hiddenToTray);
            if (_windowActive && ViewModel.SelectedChat is { } open) Notifications.Clear(open.Id);
        };
        // Windows waking from suspend: the socket died silently while asleep, and the core's
        // keepalive needs minutes to notice. Ask for an immediate reconnect instead.
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SetupNotifications();
        SetupCalls();
        SetupStatus();
        SetupChannels();
        // The wheel, without lost notches (Helpers/SmoothScroll.cs), wherever there's a long list.
        foreach (var scrolling in new FrameworkElement[] { MessagesScroller, ChatList, StarredList, CallsList, CallsPickList, StatusPanel, ChannelsScroll,
                                                            SettingsPanel, ContactInfoView, GalleryScroll })
            SmoothScroll.Attach(scrolling);
        // The scroll report (MainWindow.SelfTest.cs): how a frame of the conversation spends its time
        // while it's scrolled. Outside #if DEBUG on purpose — an optimized build's frames are the ones
        // worth measuring, and DEBUG's are not.
        StartScrollReportIfAsked();
#if DEBUG
        // WAFLUENT_SELFTEST=scroll-stuck-live: on the linked account, the chat named in %TEMP%\wafluent-test-chat.txt is
        // scrolled up and down in quick bursts without a wheel (as many notches down as up, so it should end where it
        // began), a bubble near the middle followed on screen every frame. Frames that move against the way it was
        // last turned, and how far it ends from where it started, go to the file: positions and counts only.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "scroll-stuck-live")
            Root.Loaded += async (_, _) =>
            {
                var lines = new List<string>();
                void Save() => File.WriteAllLines(Path.Combine(Path.GetTempPath(), "wafluent-selftest.txt"), lines);
                var id = File.ReadAllText(Path.Combine(Path.GetTempPath(), "wafluent-test-chat.txt")).Trim();
                for (var i = 0; i < 40 && ViewModel.ChatById(id) is null; i++) await Task.Delay(500);
                if (ViewModel.ChatById(id) is not { } chat)
                {
                    lines.Add("the chat isn't listed");
                    Save();
                    return;
                }
                ViewModel.SelectedChat = chat;
                await Task.Delay(6000);
                // Up a long way first (WAFLUENT_TEST_UP notches; a screen and a half when it isn't set): towards the
                // top, where older messages are fetched and put in above while the list is moving.
                var far = int.TryParse(Environment.GetEnvironmentVariable("WAFLUENT_TEST_UP"), out var asked) ? asked : 10;
                for (var notch = 0; notch < far; notch++)
                {
                    SmoothScroll.Nudge(MessagesScroller, -110);
                    await Task.Delay(40);
                }
                await Task.Delay(1500);
                double Top(UIElement el) => el.TransformToVisual(MessagesScroller).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                var middle = MessagesScroller.ActualHeight / 2;
                var watched = Enumerable.Range(0, Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(Messages))
                    .Select(i => Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(Messages, i)).OfType<FrameworkElement>()
                    .Where(r => r.ActualHeight > 0 && Top(r) > 0 && Top(r) < MessagesScroller.ActualHeight).OrderBy(r => Math.Abs(Top(r) - middle)).FirstOrDefault();
                if (watched is null)
                {
                    lines.Add("no bubble to watch");
                    Save();
                    return;
                }
                var message = watched.Tag;
                var start = Top(watched);
                lines.Add($"{chat.Messages.Count} rows; watching a bubble at {start:0} of {MessagesScroller.ActualHeight:0}, offset {MessagesScroller.VerticalOffset:0} of {MessagesScroller.ScrollableHeight:0}");
                var (way, since, wrong, worst, frames, lost, stalls) = (0, 0, 0, 0.0, 0, 0, 0);
                var rowsBefore = chat.Messages.Count;
                double? before = null;
                var trace = new List<string>();
                EventHandler<object> read = (_, _) =>
                {
                    frames++;
                    since++;
                    if (!ReferenceEquals(watched.Tag, message)) { lost++; before = null; return; }
                    var top = Top(watched);
                    if (before is { } was && way != 0 && since > 3)
                    {
                        var along = (was - top) * way;   // positive: it moved the way it was turned
                        // Gliding with room to go, and nothing moved: stuck.
                        if (Math.Abs(along) < 0.05 && SmoothScroll.IsGliding(MessagesScroller)
                            && MessagesScroller.VerticalOffset > 1 && MessagesScroller.VerticalOffset < MessagesScroller.ScrollableHeight - 1) stalls++;
                        if (along < -2)
                        {
                            wrong++;
                            worst = Math.Min(worst, along);
                            if (trace.Count < 8) trace.Add($"frame {frames}: {along:0} px against the turn (bubble {was:0}->{top:0}, offset {MessagesScroller.VerticalOffset:0} of {MessagesScroller.ScrollableHeight:0})");
                        }
                    }
                    before = top;
                };
                Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += read;
                var random = new Random(7);
                for (var burst = 0; burst < 14; burst++)
                {
                    var notches = 3 + random.Next(6);
                    foreach (var direction in new[] { -1, 1 })
                    {
                        (way, since) = (direction, 0);
                        for (var notch = 0; notch < notches; notch++)
                        {
                            SmoothScroll.Nudge(MessagesScroller, direction * 110);
                            await Task.Delay(22);
                        }
                        await Task.Delay(40 + random.Next(120));
                    }
                }
                way = 0;
                await Task.Delay(1800);
                Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= read;
                lines.Add($"rows now {chat.Messages.Count} (were {rowsBefore}); offset {MessagesScroller.VerticalOffset:0} of {MessagesScroller.ScrollableHeight:0}; frames stuck while gliding: {stalls}");
                lines.Add($"{frames} frames; {wrong} moved against the turn (worst {worst:0} px); the bubble ended {(ReferenceEquals(watched.Tag, message) ? $"{Top(watched) - start:0} px from where it began" : "recycled")}; "
                          + $"frames without it: {lost}; real wheel turns: {SmoothScroll.Wheels}; list shifts followed: {SmoothScroll.Shifts} ({SmoothScroll.Shifted:0} px)");
                lines.AddRange(trace);
                Save();
            };
        // WAFLUENT_SELFTEST=settings / profile: that page.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") is "settings" or "profile")
            Root.Loaded += async (_, _) =>
            {
                await Task.Delay(2000);
                Nav.SelectedItem = Nav.MenuItems.Concat(Nav.FooterMenuItems).OfType<NavigationViewItem>()
                    .First(item => item.Tag as string == (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "profile" ? "Profile" : "Settings"));
                // The sample copy isn't linked: show the page with a made-up name.
                if (ProfilePanel.Visibility == Visibility.Visible || Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") != "profile") return;
                SectionPlaceholder.Visibility = Visibility.Collapsed;
                ProfilePanel.Visibility = LogoutButton.Visibility = Visibility.Visible;
                (ProfileAvatar.DisplayName, ProfileName.Text, ProfilePhone.Text) = ("Sample User", "Sample User", "+00 000 0000000");
            };
        // WAFLUENT_SELFTEST=chats-idle: the Chats page with no chat open.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "chats-idle")
            Root.Loaded += async (_, _) =>
            {
                await Task.Delay(2000);
                ViewModel.CloseChat();
            };
        // WAFLUENT_SELFTEST=bubble-cost: what one text bubble costs, piece by piece, away from the list: plain
        // TextBlocks in the app's font and in Segoe UI alone, then the message template itself.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "bubble-cost")
            Root.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                var lines = new List<string>();
                double Time(Action work)
                {
                    var began = System.Diagnostics.Stopwatch.GetTimestamp();
                    work();
                    return System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                }
                var room = new Windows.Foundation.Size(480, double.PositiveInfinity);
                const string words = "Thanks! Could you send me the photos from Saturday when you get a moment?";
                foreach (var (name, family) in new (string, FontFamily?)[] { ("the app's font", null), ("Segoe UI alone", new FontFamily("Segoe UI")), ("the app's font again", null) })
                {
                    var blocks = new List<TextBlock>();
                    var make = Time(() =>
                    {
                        for (var i = 0; i < 100; i++)
                        {
                            var block = new TextBlock { Text = words + i, TextWrapping = TextWrapping.Wrap };
                            if (family is not null) block.FontFamily = family;
                            blocks.Add(block);
                        }
                    });
                    var measure = Time(() => { foreach (var block in blocks) block.Measure(room); });
                    lines.Add($"100 TextBlocks in {name}: made in {make:0.0} ms, measured in {measure:0.0} ms ({measure / 100:0.00} ms each)");
                }
                var withEmoji = new List<TextBlock>();
                for (var i = 0; i < 100; i++) withEmoji.Add(new TextBlock { Text = words + " 😂❤️ " + i, TextWrapping = TextWrapping.Wrap });
                lines.Add($"100 TextBlocks with two emoji each: measured in {Time(() => { foreach (var block in withEmoji) block.Measure(room); }):0.0} ms");

                if (ViewModel.SelectedChat?.Messages.Where(m => m.Kind == MessageKind.Text && !m.IsJumbo).Take(12).ToList() is { Count: > 0 } messages
                    && Messages.ItemTemplate is Helpers.MessageTemplateSelector selector)
                {
                    var (load, bind, measured, arranged, tag, add) = (0.0, 0.0, 0.0, 0.0, 0.0, 0.0);
                    var host = new Canvas { Opacity = 0, IsHitTestVisible = false };
                    Root.Children.Add(host);
                    var rows = new List<FrameworkElement>();
                    for (var round = 0; round < 3; round++)
                        foreach (var message in messages)
                        {
                            FrameworkElement? row = null;
                            load += Time(() => row = (FrameworkElement)selector.SelectTemplate(message).LoadContent());
                            tag += Time(() => row!.Tag = message);
                            bind += Time(() => row!.DataContext = message);
                            add += Time(() => host.Children.Add(row!));
                            measured += Time(() => row!.Measure(new Windows.Foundation.Size(700, double.PositiveInfinity)));
                            arranged += Time(() => row!.Arrange(new Windows.Foundation.Rect(0, 0, 700, row.DesiredSize.Height)));
                            rows.Add(row!);
                        }
                    var n = rows.Count;
                    lines.Add($"{n} text bubbles from the template: load {load / n:0.00} ms, set its message (Tag) {tag / n:0.00} ms, set DataContext {bind / n:0.00} ms, add to the window {add / n:0.00} ms, measure {measured / n:0.00} ms, arrange {arranged / n:0.00} ms each");
                    // What putting them on screen costs: the frames after they were added.
                    var frameTimes = new List<double>();
                    long last = 0;
                    EventHandler<object> read = (_, _) =>
                    {
                        var tick = System.Diagnostics.Stopwatch.GetTimestamp();
                        if (last != 0) frameTimes.Add(System.Diagnostics.Stopwatch.GetElapsedTime(last, tick).TotalMilliseconds);
                        last = tick;
                    };
                    Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += read;
                    await Task.Delay(700);
                    Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= read;
                    lines.Add($"the frames after adding {n} bubbles at once: {string.Join(", ", frameTimes.Take(6).Select(t => $"{t:0}"))} ms (then {frameTimes.Skip(6).DefaultIfEmpty().Average():0.0} ms each)");
                    Root.Children.Remove(host);
                }
                // The same steps for every kind of row, and for a bare Grid (no template at all).
                if (Messages.ItemTemplate is Helpers.MessageTemplateSelector each && ViewModel.SelectedChat is { } open)
                {
                    var bench = new Canvas { Opacity = 0, IsHitTestVisible = false };
                    Root.Children.Add(bench);
                    foreach (var group in open.Messages.GroupBy(m => m.Kind == MessageKind.Text && m.IsJumbo ? "Jumbo" : m.IsUnreadDivider ? "UnreadDivider" : m.Kind.ToString()))
                    {
                        var (bind, add, n) = (0.0, 0.0, 0);
                        foreach (var message in group.Take(6))
                        {
                            var row = (FrameworkElement)each.SelectTemplate(message).LoadContent();
                            row.Tag = message;
                            var (b, a) = (Time(() => row.DataContext = message), Time(() => bench.Children.Add(row)));
                            (bind, add) = (bind + b, add + a);
                            if (b + a > 8) lines.Add($"  a slow {group.Key}: gif {message.IsGif}, has file {message.MediaPath is not null}, thumb {(message.Thumb?.Length ?? 0) / 1024} KB of text: set DataContext {b:0.0} ms, add {a:0.0} ms");
                            n++;
                        }
                        lines.Add($"{group.Key} x{n}: set DataContext {bind / n:0.0} ms, add to the window {add / n:0.0} ms");
                    }
                    var (plainBind, plainAdd) = (0.0, 0.0);
                    for (var i = 0; i < 10; i++)
                    {
                        var plain = new Grid();
                        plain.Children.Add(new TextBlock { Text = "plain" });
                        plainBind += Time(() => plain.DataContext = open.Messages[0]);
                        plainAdd += Time(() => bench.Children.Add(plain));
                    }
                    lines.Add($"a bare Grid x10: set DataContext {plainBind / 10:0.00} ms, add to the window {plainAdd / 10:0.00} ms");
                    Root.Children.Remove(bench);
                }
                File.WriteAllLines(Path.Combine(Path.GetTempPath(), "wafluent-selftest.txt"), lines);
            };
        // WAFLUENT_SELFTEST=scroll-cost: the sample conversation scrolled to its top and back, and what each kind of
        // row cost to build (getting the element, measuring it).
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "scroll-cost")
            Root.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                var profile = Controls.ChatLayout.Profile = [];
                // Per frame: how long it took, how much of that was the list's own measure and arrange passes
                // (and how many), and how many rows were built in it.
                var frames = new List<(double Ms, double Measure, int Passes, double Arrange, int Rows, int Built)>();
                long last = 0;
                EventHandler<object> read = (_, _) =>
                {
                    var tick = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (last != 0)
                    {
                        var measures = profile.Where(p => p.Kind == "#measure pass").ToList();
                        var arranges = profile.Where(p => p.Kind == "#arrange pass").ToList();
                        frames.Add((System.Diagnostics.Stopwatch.GetElapsedTime(last, tick).TotalMilliseconds, measures.Sum(p => p.Get), measures.Count, arranges.Sum(p => p.Get),
                                    (int)measures.Select(p => p.Measure).DefaultIfEmpty().Max(), profile.Count(p => p.Kind[0] != '#')));
                    }
                    profile.Clear();
                    last = tick;
                };
                Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += read;
                foreach (var direction in new[] { -1, 1 })
                    for (var notch = 0; notch < 45; notch++)
                    {
                        SmoothScroll.Nudge(MessagesScroller, direction * 110);
                        await Task.Delay(50);
                    }
                await Task.Delay(1200);
                Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= read;
                Controls.ChatLayout.Profile = null;
                string Line(string what, List<(double Ms, double Measure, int Passes, double Arrange, int Rows, int Built)> of) => of.Count == 0 ? $"{what}: none" :
                    $"{what}: {of.Count} frames, {of.Average(f => f.Ms):0.0} ms each; the list's measure {of.Average(f => f.Measure):0.0} ms in {of.Average(f => f.Passes):0.0} passes, arrange {of.Average(f => f.Arrange):0.0} ms; {of.Average(f => f.Rows):0} rows kept; the rest {of.Average(f => f.Ms - f.Measure - f.Arrange):0.0} ms";
                File.WriteAllLines(Path.Combine(Path.GetTempPath(), "wafluent-selftest.txt"),
                [
                    Line("frames with a row built", frames.Where(f => f.Built > 0).ToList()),
                    Line("frames with none built, list laid out", frames.Where(f => f.Built == 0 && f.Passes > 0).ToList()),
                    Line("frames where the list wasn't touched", frames.Where(f => f.Passes == 0).ToList()),
                    Line("slow frames (over 20 ms)", frames.Where(f => f.Ms > 20).ToList()),
                ]);
            };
        // WAFLUENT_SELFTEST=scroll: the wheel's glide in the sample conversation, without a wheel: five notches up in
        // quick succession, then five down, the view's position read every frame. What it did goes to the file.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "scroll")
            Root.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                var lines = new List<string>();
                foreach (var direction in new[] { -1, 1 })
                {
                    // A bubble that stays on screen for the whole glide: where it is, every frame (what the eye follows).
                    double Top(UIElement el) => el.TransformToVisual(MessagesScroller).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                    var rows = Enumerable.Range(0, Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(Messages))
                        .Select(i => Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(Messages, i)).OfType<FrameworkElement>().Where(r => r.ActualHeight > 0).ToList();
                    var watched = direction < 0 ? rows.Where(r => Top(r) is > -400 and < 260).OrderBy(r => Math.Abs(Top(r) - 100)).FirstOrDefault()
                                                : rows.Where(r => Top(r) > MessagesScroller.ActualHeight - 500 && Top(r) < MessagesScroller.ActualHeight).OrderBy(r => Math.Abs(Top(r) - (MessagesScroller.ActualHeight - 150))).FirstOrDefault();
                    if (watched is null)
                    {
                        lines.Add($"{(direction < 0 ? "up" : "down")}: no bubble to watch");
                        continue;
                    }
                    var seen = new List<double>();
                    var trace = new List<string>();
                    var frames = new List<double>();
                    long lastFrame = 0;
                    EventHandler<object> read = (_, _) =>
                    {
                        var tick = System.Diagnostics.Stopwatch.GetTimestamp();
                        if (lastFrame != 0) frames.Add(System.Diagnostics.Stopwatch.GetElapsedTime(lastFrame, tick).TotalMilliseconds);
                        lastFrame = tick;
                        var top = Top(watched);
                        if (seen.Count > 0 && Math.Abs(top - seen[^1]) > 60 && trace.Count < 6)
                            trace.Add($"frame {seen.Count}: bubble {seen[^1]:0}->{top:0}, offset {MessagesScroller.VerticalOffset:0} of {MessagesScroller.ScrollableHeight:0}, in tree {watched.Parent is not null}, height {watched.ActualHeight:0}");
                        seen.Add(top);
                    };
                    var start = Top(watched);
                    Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += read;
                    for (var notch = 0; notch < 5; notch++)
                    {
                        SmoothScroll.Nudge(MessagesScroller, direction * 110);
                        await Task.Delay(45);
                    }
                    var gliding = frames.Count;
                    var stopped = seen.Count;   // the wheel has stopped: what moves from here is the coast
                    await Task.Delay(1800);
                    Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= read;
                    // Scrolling up moves a bubble down the screen, and the other way round.
                    var steps = seen.Zip(seen.Skip(1), (a, b) => (a - b) * direction).ToList();
                    var moving = steps.Where(s => Math.Abs(s) > 0.01).ToList();
                    lines.Add($"{(direction < 0 ? "up" : "down")}: a bubble moved {(start - Top(watched)) * direction:0} px on screen (asked for {5 * 110}); "
                              + $"{moving.Count} frames moved, {moving.Count(s => s < 0)} the wrong way, biggest step {(moving.Count > 0 ? moving.Max() : 0):0.0}, most backwards {(moving.Count > 0 ? Math.Min(0, moving.Min()) : 0):0.0}; "
                              + $"FRAMES longest {frames.Take(Math.Max(gliding + 40, 1)).DefaultIfEmpty().Max():0} ms, over 20 ms: {frames.Take(gliding + 40).Count(f => f > 20)}, over 33 ms: {frames.Take(gliding + 40).Count(f => f > 33)} of {Math.Min(frames.Count, gliding + 40)}; after the last notch it coasted {Math.Abs(seen[^1] - seen[Math.Min(stopped, seen.Count - 1)]):0} px over {steps.Skip(stopped).Count(s => Math.Abs(s) > 0.01)} frames");
                }
                lines.Add($"scrolling areas that glide: {SmoothScroll.Count}; real wheel turns during the test: {SmoothScroll.Wheels}; list shifts followed: {SmoothScroll.Shifts} ({SmoothScroll.Shifted:0} px); "
                          + $"window in front: {_windowActive}; chat open: {ViewModel.SelectedChat?.Messages.Count} messages");
                File.WriteAllLines(Path.Combine(Path.GetTempPath(), "wafluent-selftest.txt"), lines);
            };
        // WAFLUENT_SELFTEST=range: an older page going in above the conversation — as one range
        // notification, as ten of its own (what Prepend does), and as a Reset — and what the
        // repeater's layout is told about each, whether the heights it had already measured survive,
        // and whether the row being watched stays where it is on screen. Goes to the file.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "range")
            Root.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                var lines = new List<string>();
                void Save() => File.WriteAllLines(Path.Combine(Path.GetTempPath(), "wafluent-selftest.txt"), lines);
                var chat = ViewModel.SelectedChat ?? ViewModel.Chats.FirstOrDefault();
                if (chat is null)
                {
                    lines.Add("no conversation to try it on");
                    Save();
                    return;
                }
                ViewModel.SelectedChat = chat;
                var rows = chat.Messages;
                var layout = Messages.Layout as Controls.ChatLayout;
                var now = DateTime.Now;
                Message Line(int minutes, string text)
                {
                    var when = now.AddMinutes(minutes);
                    return new Message
                    {
                        Id = $"selftest-{minutes}",
                        Kind = MessageKind.Text,
                        Text = text,
                        Timestamp = when,
                        UnixTs = new DateTimeOffset(when).ToUnixTimeSeconds(),
                    };
                }
                List<Message> Older(int from) => Enumerable.Range(0, 10).Select(i => Line(from + i, $"older {from + i}")).ToList();
                static double Top(FrameworkElement row, ScrollViewer view) =>
                    row.TransformToVisual(view).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                FrameworkElement? Middle() => Enumerable.Range(0, Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(Messages))
                    .Select(i => Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(Messages, i)).OfType<FrameworkElement>()
                    .Where(r => r.ActualHeight > 0 && Top(r, MessagesScroller) > 0 && Top(r, MessagesScroller) < MessagesScroller.ActualHeight)
                    .OrderBy(r => Math.Abs(Top(r, MessagesScroller) - MessagesScroller.ActualHeight / 2)).FirstOrDefault();
                // Where a message's row is on screen, whenever it has one built.
                double Where(Message? message)
                {
                    var index = message is null ? -1 : rows.IndexOf(message);
                    return index >= 0 && Messages.TryGetElement(index) is FrameworkElement row ? Top(row, MessagesScroller) : double.NaN;
                }
                string Told() => string.Join(", ", Controls.ChatLayout.Told ?? []) is { Length: > 0 } told ? told : "nothing";
                // One change, and what the layout made of it: what it was told, the heights it kept,
                // where the row that was being watched ended up, and how many rows had to be built.
                async Task Step(string what, Action change)
                {
                    var watched = Middle()?.Tag as Message;
                    var began = Where(watched);
                    Controls.ChatLayout.Told = [];
                    var passFrom = Controls.ChatLayout.Passes?.Count ?? 0;
                    var prepared = 0;
                    void Prepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs e) => prepared++;
                    Messages.ElementPrepared += Prepared;
                    Exception? threw = null;
                    try
                    {
                        change();
                    }
                    catch (Exception e)
                    {
                        threw = e;
                    }
                    await Task.Delay(600);
                    Messages.ElementPrepared -= Prepared;
                    var ended = Where(watched);
                    var (built, fresh, swapped, arranged) = (0, 0, 0, 0);
                    var passes = Controls.ChatLayout.Passes ?? [];
                    for (var i = passFrom; i < passes.Count; i++)
                    {
                        built += passes[i].Built;
                        fresh += passes[i].Fresh;
                        swapped += passes[i].Swapped;
                        arranged += passes[i].Rows;
                    }
                    lines.Add($"{what}: the layout was told {Told()}" + (threw is null ? "" : $" — IT THREW {threw.GetType().Name}: {threw.Message}"));
                    lines.Add($"  {rows.Count} rows; the layout knows {layout?.KnownRows} heights and measured {layout?.MeasuredRows}; "
                              + $"offset {MessagesScroller.VerticalOffset:0} of {MessagesScroller.ScrollableHeight:0}; "
                              + $"the row watched {(double.IsNaN(ended) ? "is not on screen any more" : $"is {ended - began:0} px from where it began")}");
                    lines.Add($"  {passes.Count - passFrom} pass(es) after it arranged {arranged} rows and built {built} ({fresh} new, {swapped} another message's); {prepared} element(s) prepared");
                    Save();
                }

                // Long enough to be built as it scrolls: the sample conversation is short.
                rows.ReplaceAll(Enumerable.Range(0, 300).Select(i => Line(i - 300, $"line {i}")).ToList());
                await Task.Delay(800);
                MessagesScroller.ChangeView(null, 1200, null, disableAnimation: true);
                await Task.Delay(500);
                lines.Add($"300 rows, scrolled to {MessagesScroller.VerticalOffset:0} of {MessagesScroller.ScrollableHeight:0}; "
                          + $"the layout knows {layout?.KnownRows} heights and measured {layout?.MeasuredRows}");
                Save();
                Controls.ChatLayout.Passes = [];
                await Step("ten rows above, one range Add", () => rows.InsertRange(0, Older(-400)));
                await Step("ten rows below, one range Add", () => rows.InsertRange(rows.Count, Older(-600).Select(m => m).ToList()));
                await Step("ten rows above, ten Add notifications", () => { var more = Older(-500); for (var i = 0; i < more.Count; i++) rows.Insert(i, more[i]); });
                await Step("ten rows above, one range Add and a Reset", () =>
                {
                    rows.InsertRange(0, Older(-700));
                    rows.ReplaceAll(rows.ToList());
                });
                await Step("the same contents again, as a Reset", () => rows.ReplaceAll(rows.ToList()));
                Controls.ChatLayout.Told = null;
                Controls.ChatLayout.Passes = null;
                Save();
            };
        // WAFLUENT_SELFTEST=open: chats opened on the linked account, timed end to end — when the
        // first page is asked for, when it is in the list, when its first bubble is built, when the
        // frame holding it is drawn — with what the rest of that page does as it arrives behind
        // those rows (the list's height, and how far the view is from its end throughout), then an
        // older page above. Two chats are opened: one cold (the message template's first use) and
        // one warm, which is the number that repeats. WAFLUENT_TEST_CHAT=<part of a name> picks the
        // first. Goes to the file; the app closes itself when it's done.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "open")
            Root.Loaded += async (_, _) =>
            {
                var lines = new List<string>();
                void Save() => File.WriteAllLines(Path.Combine(Path.GetTempPath(), "wafluent-selftest.txt"), lines);
                string Told() => string.Join(", ", Controls.ChatLayout.Told ?? []) is { Length: > 0 } told ? told : "nothing";
                // How far the view is from the end of the list: 0 is at the end.
                double FromEnd() => MessagesScroller.ScrollableHeight - MessagesScroller.VerticalOffset;
                static async Task<double> Wait(Task<double> task, int milliseconds)
                {
                    var done = await Task.WhenAny(task, Task.Delay(milliseconds));
                    return done == task ? await task : -1;
                }

                // Opens one chat and times the way to its first rows being on screen; with `filling`,
                // it also watches the rest of the page arrive and then asks for an older page.
                async Task Open(Chat chat, bool filling)
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    var inList = new TaskCompletionSource<double>();
                    var firstRow = new TaskCompletionSource<double>();
                    var drawn = new TaskCompletionSource<double>();
                    var moves = new List<string>();
                    var (lastRows, lastExtent) = (0, 0.0);
                    void Listed() => inList.TrySetResult(clock.Elapsed.TotalMilliseconds);
                    void Prepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs e)
                    {
                        if (inList.Task.IsCompleted) firstRow.TrySetResult(clock.Elapsed.TotalMilliseconds);
                    }
                    void Frame(object? sender, object e)
                    {
                        if (inList.Task.IsCompleted && !drawn.Task.IsCompleted) drawn.TrySetResult(clock.Elapsed.TotalMilliseconds);
                        var (count, height) = (chat.Messages.Count, MessagesScroller.ScrollableHeight);
                        if (count == lastRows && Math.Abs(height - lastExtent) < 1) return;
                        moves.Add($"{clock.Elapsed.TotalMilliseconds:0} ms: {count} rows, {height:0} px tall, {FromEnd():0} px from the end");
                        (lastRows, lastExtent) = (count, height);
                    }

                    ViewModel.ConversationChanged += Listed;
                    Messages.ElementPrepared += Prepared;
                    Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += Frame;
                    ViewModel.SelectedChat = chat;
                    var listed = await Wait(inList.Task, 30_000);
                    var (rowsAtList, extentAtList) = (chat.Messages.Count, MessagesScroller.ScrollableHeight);
                    var rowBuilt = await Wait(firstRow.Task, 5_000);
                    var frameDrawn = await Wait(drawn.Task, 5_000);
                    lines.Add($"\"{chat.Name}\" ({(chat.IsGroup ? "group" : "1:1")}, {chat.Unread} unread): in the list at {listed:0} ms — "
                              + $"{rowsAtList} rows, the list {extentAtList:0} px tall, {FromEnd():0} px from the end; "
                              + $"its first bubble built at {rowBuilt:0} ms, the frame with it drawn at {frameDrawn:0} ms");
                    Save();
                    await Task.Delay(filling ? 4000 : 1500);
                    lines.Add($"  as it filled: {(moves.Count == 0 ? "nothing changed" : string.Join("; ", moves))}");
                    lines.Add($"  after it: {chat.Messages.Count} rows, {MessagesScroller.ScrollableHeight:0} px tall, {FromEnd():0} px from the end");
                    Save();
                    if (filling)
                    {
                        Controls.ChatLayout.Told = [];
                        var (countBefore, extentBefore) = (chat.Messages.Count, MessagesScroller.ScrollableHeight);
                        ViewModel.LoadOlder(chat, 100);
                        await Task.Delay(3000);
                        lines.Add($"  an older page: the layout was told {Told()}; {countBefore} -> {chat.Messages.Count} rows, "
                                  + $"{extentBefore:0} -> {MessagesScroller.ScrollableHeight:0} px tall, {FromEnd():0} px from the end");
                        Controls.ChatLayout.Told = null;
                        Save();
                    }
                    Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= Frame;
                    ViewModel.ConversationChanged -= Listed;
                    Messages.ElementPrepared -= Prepared;
                }

                var waited = 0;
                for (; waited < 90 && ViewModel.Chats.Count == 0; waited++) await Task.Delay(1000);
                lines.Add($"{(ViewModel.Linked ? "linked" : "not linked")}: {ViewModel.Chats.Count} chats after {waited} s");
                Save();
                if (ViewModel.Chats.Count == 0)
                {
                    Close();
                    return;
                }

                var wanted = Environment.GetEnvironmentVariable("WAFLUENT_TEST_CHAT");
                Chat? pick = null;
                if (wanted is { Length: > 0 })
                    pick = ViewModel.Chats.FirstOrDefault(c => c.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase));
                pick ??= ViewModel.Chats.Where(c => c.Unread == 0 && !c.MarkedUnread && !c.MessagesLoaded)
                                        .OrderByDescending(c => c.IsGroup).ThenByDescending(c => c.LastActivity).FirstOrDefault();
                pick ??= ViewModel.Chats.FirstOrDefault(c => !c.MessagesLoaded);
                if (pick is not { } first)
                {
                    lines.Add("no chat left to open");
                    Save();
                    Close();
                    return;
                }
                await Open(first, filling: true);
                if (ViewModel.Chats.FirstOrDefault(c => c != first && !c.MessagesLoaded && c.Unread == 0) is { } second)
                    await Open(second, filling: false);
                lines.Add("done");
                Save();
                await Task.Delay(500);
                Close();
            };
#endif
#if DEBUG
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "attach")
            Messages.Loaded += async (_, _) => { await Task.Delay(3000); Attach_Click(AttachButton, new RoutedEventArgs()); };
        // WAFLUENT_SELFTEST=poll-dialog | contact-dialog | photo-dialog: opens that attach dialog.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") is "poll-dialog" or "contact-dialog" or "photo-dialog")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(3000);
                switch (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST"))
                {
                    case "poll-dialog": OpenPoll(); break;
                    case "contact-dialog": OpenContacts(); break;
                    default:
                        var files = new List<Windows.Storage.StorageFile>();
                        foreach (var path in Directory.GetFiles(@"C:\Windows\Web\Screen", "*.jpg").Take(2))
                            files.Add(await Windows.Storage.StorageFile.GetFileFromPathAsync(path));
                        files.Add(await Windows.Storage.StorageFile.GetFileFromPathAsync(@"C:\Windows\win.ini"));
                        await OpenComposerAsync(files, documents: false);
                        break;
                }
            };
        // WAFLUENT_SELFTEST=uploading: "sends" a photo and a document and holds them uploading.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "uploading")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(3000);
                var files = new List<Windows.Storage.StorageFile>
                {
                    await Windows.Storage.StorageFile.GetFileFromPathAsync(Directory.GetFiles(@"C:\Windows\Web\Screen", "*.jpg")[0]),
                    await Windows.Storage.StorageFile.GetFileFromPathAsync(@"C:\Windows\win.ini"),
                };
                await OpenComposerAsync(files, documents: false);
                SendComposer();
                foreach (var m in ViewModel.SelectedChat!.Messages.TakeLast(2)) { m.IsUploading = true; m.Delivery = Delivery.Pending; }
            };
        // WAFLUENT_SELFTEST=compress: SD and HD of WAFLUENT_TEST_PHOTO / WAFLUENT_TEST_VIDEO, to %TEMP%\wafluent-selftest.txt.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "compress")
            Messages.Loaded += async (_, _) =>
            {
                var lines = new List<string>();
                var failures = 0;
                void Check(bool condition, string name)
                {
                    lines.Add($"{(condition ? "PASS" : "FAIL")} {name}");
                    if (!condition) failures++;
                }
                foreach (var hd in new[] { false, true })
                {
                    try
                    {
                        var photo = Environment.GetEnvironmentVariable("WAFLUENT_TEST_PHOTO")!;
                        var (p, w, h) = await MediaCompression.PhotoAsync(photo, hd);
                        Check(w > 0 && h > 0 && File.Exists(p), $"photo {(hd ? "HD" : "SD")} output exists with nonzero dimensions");
                        lines.Add($"photo {(hd ? "HD" : "SD")}: {w}x{h} {new FileInfo(p).Length / 1024} KB (from {new FileInfo(photo).Length / 1024} KB)");
                        if (Environment.GetEnvironmentVariable("WAFLUENT_TEST_GIF") is { Length: > 0 } gif)
                        {
                            lines.Add($"sniffed: {MediaCompression.Sniff(gif)}");
                            if (await MediaCompression.GifAsync(gif) is { } preparedGif)
                            {
                                var gifOk = preparedGif.Outcome != MediaPreparationOutcome.Failed
                                    && preparedGif.Width > 0 && preparedGif.Height > 0 && File.Exists(preparedGif.Path);
                                Check(gifOk, $"GIF preparation: {preparedGif.Reason}");
                                if (gifOk)
                                {
                                    var actual = Mp4Parser.Parse(preparedGif.Path);
                                    Check(actual.Error is null && actual.ContainerMime == "video/mp4"
                                        && actual.VideoTracks.Count == 1 && actual.VideoTracks[0].Codec == Mp4Codec.Avc,
                                        $"GIF output is one H.264 MP4 track: {actual.Error ?? actual.ContainerMime}");
                                }
                                lines.Add($"gif: {preparedGif.Outcome} {preparedGif.Width}x{preparedGif.Height} {preparedGif.Seconds}s {preparedGif.Mime} -> {preparedGif.Path}");
                            }
                            else lines.Add("gif: one frame (sent as a photo)");
                        }
                        var video = Environment.GetEnvironmentVariable("WAFLUENT_TEST_VIDEO")!;
                        var metadata = await VideoMetadataAsync(await Windows.Storage.StorageFile.GetFileFromPathAsync(video));
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        var prepared = await MediaCompression.VideoAsync(video, metadata.Width, metadata.Height, metadata.Seconds,
                            hd, requireMp4: false, CancellationToken.None);
                        sw.Stop();
                        var videoOk = prepared.Outcome != MediaPreparationOutcome.Failed
                            && prepared.Width > 0 && prepared.Height > 0 && prepared.Mime.Length > 0 && File.Exists(prepared.Path);
                        Check(videoOk, $"video {(hd ? "HD" : "SD")} preparation: {prepared.Reason}");
                        if (videoOk)
                        {
                            var actual = Mp4Parser.Parse(prepared.Path);
                            Check(actual.Error is null && actual.Width == prepared.Width && actual.Height == prepared.Height
                                && actual.VideoTracks.Count == 1,
                                $"video output metadata matches the preparation result: {actual.Error ?? $"{actual.Width}x{actual.Height}"}");
                        }
                        lines.Add($"video {(hd ? "HD" : "SD")}: {prepared.Outcome} {prepared.Width}x{prepared.Height} {prepared.Seconds}s {prepared.Mime} "
                            + $"{(File.Exists(prepared.Path) ? new FileInfo(prepared.Path).Length / 1024 : 0)} KB (from {new FileInfo(video).Length / 1024} KB) in {sw.ElapsedMilliseconds} ms");
                    }
                    catch (Exception e) { failures++; lines.Add("FAIL " + e); }
                }
                lines.Add($"{failures} failure(s)");
                File.WriteAllLines(Path.Combine(Path.GetTempPath(), "wafluent-selftest.txt"), lines);
            };
        // WAFLUENT_SELFTEST=video: plays WAFLUENT_TEST_VIDEO in the video lightbox.
        // WAFLUENT_SELFTEST=lightbox: opens the last photo on screen in the photo lightbox.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") is "video" or "lightbox")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(3000);
                if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "video")
                {
                    if (Environment.GetEnvironmentVariable("WAFLUENT_TEST_CHAT") is { Length: > 0 } name
                        && ViewModel.Chats.FirstOrDefault(c => c.Name == name) is { } testChat)
                    {
                        ChatList.SelectedItem = testChat;
                        await Task.Delay(1500);
                    }
                    // From a video bubble on screen when there is one (the flight), else on its own.
                    var bubble = Descendants(Messages).OfType<FrameworkElement>()
                        .Where(f => f.Tag is Message { Kind: MessageKind.Video, IsGif: false } && f.ActualWidth > 0)
                        .OrderBy(f => f.ActualWidth).FirstOrDefault();
                    var video = bubble?.Tag as Message ?? new Message { Kind = MessageKind.Video, HasMedia = true, MediaWidth = 300, MediaHeight = 200 };
                    video.MediaPath = Environment.GetEnvironmentVariable("WAFLUENT_TEST_VIDEO");
                    OpenVideo(video, bubble);
                    return;
                }
                var picture = Descendants(Messages).OfType<FrameworkElement>()
                    .Where(f => f.Tag is Message { Kind: MessageKind.Image, MediaPath: not null } && f.ActualWidth > 0)
                    .OrderBy(f => f.ActualWidth).FirstOrDefault();
                if (picture?.Tag is Message m) OpenViewer(m, picture);
            };
        // WAFLUENT_SELFTEST=search: searches the open chat for WAFLUENT_TEST_QUERY.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "search")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(3000);
                OpenSearch();
                MessageSearchBox.Text = Environment.GetEnvironmentVariable("WAFLUENT_TEST_QUERY") ?? "the";
            };
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "info")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(3000);
                if (ViewModel.SelectedChat?.Messages.LastOrDefault(m => m.IsOutgoing && m.Kind == MessageKind.Text) is { } mine) OpenMessageInfo(mine);
            };
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "edit")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(3000);
                if (ViewModel.SelectedChat?.Messages.LastOrDefault(m => m.IsOutgoing && m.Kind == MessageKind.Text) is { } mine)
                {
                    mine.UnixTs = DateTimeOffset.Now.ToUnixTimeSeconds();   // sample messages are old
                    BeginEdit(mine);
                }
            };
        // WAFLUENT_SELFTEST=open: opens the chat named WAFLUENT_TEST_CHAT.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "open")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                if (ViewModel.Chats.FirstOrDefault(c => c.Name == Environment.GetEnvironmentVariable("WAFLUENT_TEST_CHAT")) is { } target)
                    ChatList.SelectedItem = target;
            };
        // WAFLUENT_SELFTEST=mention: in WAFLUENT_TEST_CHAT, types "hi @" (the list opens).
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "mention")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                if (ViewModel.Chats.FirstOrDefault(c => c.Name == Environment.GetEnvironmentVariable("WAFLUENT_TEST_CHAT")) is { } target)
                    ChatList.SelectedItem = target;
                await Task.Delay(1000);
                ComposerBox.Text = "hi @";
                ComposerBox.SelectionStart = ComposerBox.Text.Length;
                UpdateMentions();
                if (Environment.GetEnvironmentVariable("WAFLUENT_TEST_SEND") == "1")
                {
                    await Task.Delay(800);
                    ApplyMention();
                    ComposerBox.Text += "see you there";
                    SendCurrent();
                }
            };
        // WAFLUENT_SELFTEST=link: types WAFLUENT_TEST_TEXT into the composer (the link card should appear).
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "link")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                ComposerBox.Text = Environment.GetEnvironmentVariable("WAFLUENT_TEST_TEXT") ?? "";
                ComposerBox.SelectionStart = ComposerBox.Text.Length;
                if (Environment.GetEnvironmentVariable("WAFLUENT_TEST_SEND") == "1")
                {
                    await Task.Delay(6000);
                    SendCurrent();
                }
            };
        // WAFLUENT_SELFTEST=voice: encodes WAFLUENT_TEST_WAV (no microphone) to %TEMP%\wafluent-selftest.txt,
        // and shows the recording bar.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "voice")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                var result = VoiceRecorder.EncodeWav(Environment.GetEnvironmentVariable("WAFLUENT_TEST_WAV")!);
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "wafluent-selftest.txt"),
                    result is var (p, s, w) ? $"{p}\n{s}\n{string.Join(",", w)}" : "none");
                RecordingTime.Text = "0:04";
                var rnd = new Random(4);
                for (var i = 0; i < 48; i++) RecordingWave.Push(i < 14 ? 0.3 + rnd.NextDouble() * 0.6 : rnd.NextDouble() < 0.2 ? 0.1 : 0);
                RecordingBar.Visibility = Visibility.Visible;
            };
        // WAFLUENT_SELFTEST=notify: notifies for a sample chat, counts WAFluent's notifications, removes them.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "notify")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                var chat = ViewModel.Chats.First(c => c.Name == "Maya Kasuma");
                chat.IsMuted = false;
                _windowActive = false;
                Notify(chat, new Message { Id = "selftest-1", Text = "Test notification from WAFluent", Kind = MessageKind.Text });
                await Task.Delay(1500);
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "wafluent-selftest.txt"), $"shown={Notifications.Count()}");
                Notifications.ClearAll();
            };
        // WAFLUENT_SELFTEST=reply: replies to the photo in the open chat (the quote above the composer).
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "reply")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                if (ViewModel.SelectedChat?.Messages.FirstOrDefault(m => m.Kind == MessageKind.Image) is { } photo) ViewModel.BeginReply(photo);
            };
        // WAFLUENT_SELFTEST=miniplayer: opens the open chat's voice note (WAFLUENT_TEST_WAV, paused at 40 %), then
        // another chat, so the mini player shows. It never plays out loud.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "miniplayer")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                if (ViewModel.SelectedChat?.Messages.FirstOrDefault(m => m.Kind == MessageKind.Voice) is not { } note) return;
                note.MediaPath = Environment.GetEnvironmentVariable("WAFLUENT_TEST_WAV");
                AudioPlayback.Load(note);   // paused: nothing plays
                AudioPlayback.Seek(note, 0.4);
                ChatList.SelectedItem = ViewModel.Chats.First(c => c.Name == "Baking Club");
            };
        // WAFLUENT_SELFTEST=dragout: the named copies a drag out of the photo and the document would hand to Explorer
        // (to %TEMP%\wafluent-selftest.txt), then the photo's menu.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "dragout")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                var lines = new List<string>();
                foreach (var m in ViewModel.SelectedChat!.Messages.Where(m => m.Kind is MessageKind.Image or MessageKind.File && m.MediaPath is not null))
                {
                    var copy = NamedCopy(m, m.MediaPath!);
                    lines.Add($"{Path.GetFileName(copy)} | same={File.ReadAllBytes(copy).AsSpan().SequenceEqual(File.ReadAllBytes(m.MediaPath!))}");
                }
                File.WriteAllLines(Path.Combine(Path.GetTempPath(), "wafluent-selftest.txt"), lines);
                if (ViewModel.SelectedChat.Messages.LastOrDefault(m => m.Kind == MessageKind.Image) is { } photo)
                    BuildMessageMenu(photo, Messages, null).ShowAt(Messages, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = new Windows.Foundation.Point(600, 300) });
            };
        // WAFLUENT_SELFTEST=forward: opens Forward message to for the open chat's last message, two chats ticked.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "forward")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                await ForwardAsync((Message[])[ViewModel.SelectedChat!.Messages.Last(m => m.Kind == MessageKind.Text)]);
                foreach (var row in _contacts.Skip(1).Take(2)) row.Picked = true;
                UpdatePickedContacts();
            };
        // WAFLUENT_SELFTEST=drafts | back: types a draft in the open chat and opens another ("Draft: …" in the list);
        // "back" then goes back (the mouse's back button), and the draft is in the composer again.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") is "drafts" or "back")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                ComposerBox.Text = "See you at 6, can you bring the";
                await Task.Delay(300);
                ViewModel.SelectedChat = ViewModel.Chats.First(c => c.Name == "Baking Club");
                if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") != "back") return;
                await Task.Delay(800);
                GoBack();
            };
        // WAFLUENT_SELFTEST=gallery | gallery-docs | gallery-links: Contact info › Media, links and docs on that tab.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") is { } galleryTest && galleryTest.StartsWith("gallery"))
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                OpenInfo();
                await Task.Delay(500);
                OpenGallery();
                GalleryTabs.Items[galleryTest switch { "gallery-docs" => 1, "gallery-links" => 2, _ => 0 }].IsSelected = true;
            };
        // WAFLUENT_SELFTEST=recorder: "records" WAFLUENT_TEST_WAV through the recorder's audio graph (not the microphone)
        // for 2 s; the recorded length and level go to %TEMP%\wafluent-selftest.txt.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "recorder")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2000);
                VoiceRecorder.TestInput = Environment.GetEnvironmentVariable("WAFLUENT_TEST_WAV");
                var recorder = new VoiceRecorder();
                string result;
                try
                {
                    await recorder.StartAsync();
                    await Task.Delay(2000);
                    result = $"elapsed={recorder.Elapsed.TotalSeconds:0.00} level={recorder.Level:0.000}";
                    await recorder.CancelAsync();
                }
                catch (Exception ex) { result = "failed: " + ex; }
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "wafluent-selftest.txt"), result);
            };
        // WAFLUENT_SELFTEST=playsent: encodes WAFLUENT_TEST_WAV like a sent voice note and opens it in a muted player;
        // whether it opened (and its length) goes to %TEMP%\wafluent-selftest.txt.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "playsent")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(1500);
                // WAFLUENT_TEST_OGG: check an existing voice note instead (still muted).
                var encoded = Environment.GetEnvironmentVariable("WAFLUENT_TEST_OGG") is { } ogg
                    ? (ogg, 0, Array.Empty<byte>())
                    : VoiceRecorder.EncodeWav(Environment.GetEnvironmentVariable("WAFLUENT_TEST_WAV")!);
                var result = new TaskCompletionSource<string>();
                var player = new Windows.Media.Playback.MediaPlayer { IsMuted = true };
                player.MediaOpened += (p, _) => result.TrySetResult($"opened {p.PlaybackSession.NaturalDuration}");
                player.MediaFailed += (_, e) => result.TrySetResult($"failed {e.Error} {e.ErrorMessage} 0x{e.ExtendedErrorCode?.HResult:X8}");
                player.Source = Windows.Media.Core.MediaSource.CreateFromUri(new Uri(encoded!.Value.Path));
                var done = await Task.WhenAny(result.Task, Task.Delay(5000));
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "wafluent-selftest.txt"),
                    $"{encoded.Value.Path} {new FileInfo(encoded.Value.Path).Length} bytes: " + (done == result.Task ? result.Task.Result : "timeout"));
                player.Dispose();
            };
        // WAFLUENT_SELFTEST=sendvoice: sends WAFLUENT_TEST_WAV as a voice note in the open chat, presses its play
        // button (muted), presses it again while the note is being decoded, and writes what happened to
        // %TEMP%\wafluent-selftest.txt.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "sendvoice")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2000);
                AudioPlayback.Muted = true;
                var (path, seconds, waveform) = VoiceRecorder.EncodeWav(Environment.GetEnvironmentVariable("WAFLUENT_TEST_WAV")!)!.Value;
                ViewModel.SendVoice(path, seconds, waveform);
                ScrollToBottom();
                await Task.Delay(1500);
                var note = ViewModel.SelectedChat!.Messages.Last(m => m.Kind == MessageKind.Voice);
                var lines = new List<string> { $"path={note.MediaPath} hasFile={note.HasMediaFile} loading={note.IsMediaLoading} delivery={note.Delivery}" };
                var player = FindDescendant(Messages, e => e is Controls.VoicePlayer { Message: { } v } && v == note) as Controls.VoicePlayer;
                var button = player is null ? null : FindDescendant(player, e => e is Button { Name: "PlayButton" }) as Button;
                lines.Add($"player={player is not null} button={button is not null} enabled={button?.IsEnabled}");
                if (button is not null)
                {
                    new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button).Invoke();
                    // Windows won't open a WhatsApp OGG here, so the note is decoded before it plays: the
                    // bubble waits with a ring, and a press made while it waits must not decode it again.
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    while (!AudioPlayback.IsPreparing && watch.ElapsedMilliseconds < 5000) await Task.Delay(20);
                    var ring = FindDescendant(player!, e => e is ProgressRing { Name: "LoadingRing" }) as ProgressRing;
                    lines.Add($"preparing={AudioPlayback.IsPreparing} ring={ring?.IsActive} waited={watch.ElapsedMilliseconds} ms");
                    if (AudioPlayback.IsPreparing)
                    {
                        new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button).Invoke();
                        await Task.Delay(100);
                        lines.Add($"after a second press: preparing={AudioPlayback.IsPreparing} current={AudioPlayback.Current == note}");
                    }
                    await Task.Delay(4000);
                    lines.Add($"current={AudioPlayback.Current == note} playing={AudioPlayback.IsPlaying} position={AudioPlayback.Position} ring={ring?.IsActive}");
                }
                File.WriteAllLines(Path.Combine(Path.GetTempPath(), "wafluent-selftest.txt"), lines);
            };
        // WAFLUENT_SELFTEST=disappearing: marks Family Foodies unread (a dot), turns 7 days on for the open chat and
        // opens Contact info › Disappearing messages.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "disappearing")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                ViewModel.ChatAction(ViewModel.Chats.First(c => c.Name == "Family Foodies"), "markUnread");
                ViewModel.SetEphemeral(ViewModel.SelectedChat!, 604_800);
                OpenInfo();
                await Task.Delay(300);
                OpenDisappearing();
            };
        // WAFLUENT_SELFTEST=pins: pins three of the open chat's messages (24 hours, 7 days, 30 days) and shows the second
        // in the banner. WAFLUENT_SELFTEST=chatstarred: stars two messages and opens Contact info › Starred messages.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") is "pins" or "chatstarred")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                var chat = ViewModel.SelectedChat!;
                var texts = chat.Messages.Where(m => m.Kind == MessageKind.Text && !m.IsDeleted).TakeLast(3).ToList();
                if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "pins")
                {
                    int[] seconds = [86_400, 604_800, 2_592_000];
                    for (var i = 0; i < texts.Count; i++) ViewModel.PinMessage(texts[i], true, seconds[i]);
                    chat.PinIndex = 1;
                    return;
                }
                ViewModel.Star(texts.Take(2), true);
                OpenInfo();
                await Task.Delay(300);
                OpenChatStarred();
            };
        // WAFLUENT_SELFTEST=jump: goes to the open chat's first message (as a pin or a quote does).
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "jump")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                var first = ViewModel.SelectedChat!.Messages.First(m => m.Kind == MessageKind.Text);
                ViewModel.Reveal(first.Id, first.UnixTs);
            };
        // WAFLUENT_SELFTEST=hand: which cursor the window shows over a button, the conversation's background and a
        // chat row (to %TEMP%\wafluent-selftest.txt); then Contact info › Edit for the open chat.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "hand")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                var row = ChatList.ContainerFromIndex(1) as DependencyObject;
                File.WriteAllLines(Path.Combine(Path.GetTempPath(), "wafluent-selftest.txt"),
                [
                    "attach button: " + Helpers.HandCursor.Probe(Root, AttachButton),
                    "conversation background: " + Helpers.HandCursor.Probe(Root, MessagesScroller),
                    "chat row: " + (row is null ? "no row" : Helpers.HandCursor.Probe(Root, row)),
                    "composer text box: " + Helpers.HandCursor.Probe(Root, ComposerBox),
                ]);
                OpenInfo();
                await Task.Delay(300);
                OpenNewContact(ViewModel.SelectedChat!, edit: true);
            };
        // WAFLUENT_SELFTEST=micmenu: opens the microphone list beside the mic button.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "micmenu")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                MicDevice_Click(MicDeviceButton, new RoutedEventArgs());
            };
        // WAFLUENT_SELFTEST=micdevices: opens each microphone the way the recorder would (without recording) and
        // writes whether it opened, and which device it was, to %TEMP%\\wafluent-selftest.txt.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "micdevices")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2000);
                var lines = new List<string>();
                foreach (var (id, name) in await VoiceRecorder.MicrophonesAsync())
                {
                    string result;
                    try { result = await VoiceRecorder.ProbeAsync(id); }
                    catch (Exception ex) { result = "failed: " + ex.Message; }
                    lines.Add($"{name} -> {result}");
                }
                File.WriteAllLines(Path.Combine(Path.GetTempPath(), "wafluent-selftest.txt"), lines);
            };
        // WAFLUENT_SELFTEST=notices: goes to the open chat's disappearing-messages notices.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "notices")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                var notice = ViewModel.SelectedChat!.Messages.Last(m => m.IsTimerNotice);
                ViewModel.Reveal(notice.Id, notice.UnixTs);
            };
        // WAFLUENT_SELFTEST=newchat | newchat-number | newchat-contact | newchat-group: New chat on that page
        // (the group one with three members picked).
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") is { } newChatTest && newChatTest.StartsWith("newchat"))
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                NewChat_Click(this, new RoutedEventArgs());
                await Task.Delay(400);
                switch (newChatTest)
                {
                    case "newchat-number":
                        NewChatDialpad_Click(this, new RoutedEventArgs());
                        NumberBox.Text = "+44 20 7946 0123";
                        break;
                    case "newchat-contact":
                        NewContact_Click(this, new RoutedEventArgs());
                        NewContactFirst.Text = "Sara";
                        NewContactPhone.Text = "300 1234567";
                        break;
                    case "newchat-group":
                        NewGroup_Click(this, new RoutedEventArgs());
                        _groupMembers.AddRange(_newChatContacts.Take(3));
                        RebuildGroupChips();
                        FilterNewChat();
                        break;
                    case "newchat-blocked":   // a blocked contact in the list, then picked: the prompt
                        var blocked = _newChatContacts.First(c => c.Name == "Mark Rogers");
                        blocked.IsBlocked = true;
                        blocked.Subtitle = "Contact is blocked";
                        NewGroup_Click(this, new RoutedEventArgs());
                        _groupMembers.AddRange(_newChatContacts.Take(2));
                        RebuildGroupChips();
                        FilterNewChat();
                        await Task.Delay(300);
                        _ = PickMemberAsync(blocked);
                        break;
                }
            };
        // WAFLUENT_SELFTEST=group | groupinfo | groupinfo-name | groupsearch: the sample group at its start (the intro
        // card), its Group info, Group info with the name being edited, and Search messages.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") is { } groupTest && groupTest.StartsWith("group"))
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                ChatList.SelectedItem = ViewModel.Chats.First(c => c.Name == "Baking Club");
                await Task.Delay(900);
                switch (groupTest)
                {
                    case "group": MessagesScroller.ChangeView(null, 0, null, true); break;
                    case "groupinfo": OpenInfo(); break;
                    case "groupinfo-name":
                        OpenInfo();
                        await Task.Delay(300);
                        InfoNameEdit_Click(this, new RoutedEventArgs());
                        break;
                    case "groupsearch": OpenSearch(); break;
                }
            };
        // WAFLUENT_SELFTEST=drop: shows what dragging files over the conversation looks like.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "drop")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                DropDetail.Text = $"Send to {ViewModel.SelectedChat?.Name}";
                DropOverlay.Visibility = Visibility.Visible;
            };
        // WAFLUENT_SELFTEST=paste: "pastes" WAFLUENT_TEST_PHOTO as a bare picture (a screenshot), without the clipboard.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "paste")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
                var photo = await Windows.Storage.StorageFile.GetFileFromPathAsync(Environment.GetEnvironmentVariable("WAFLUENT_TEST_PHOTO"));
                package.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(photo));
                await PasteFilesAsync(package.GetView());
            };
        // WAFLUENT_SELFTEST=recycle: opens other chats and comes back (rows are put aside and reused).
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "recycle")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                var home = ViewModel.SelectedChat;
                foreach (var name in new[] { "Baking Club", "Jason Ballmer", "Family Foodies" })
                {
                    ChatList.SelectedItem = ViewModel.Chats.First(c => c.Name == name);
                    await Task.Delay(700);
                }
                ChatList.SelectedItem = home;
                await Task.Delay(700);
                ScrollToBottom();
            };
        // WAFLUENT_SELFTEST=album: opens the album in WAFLUENT_TEST_CHAT in the album view.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "album")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(2500);
                if (ViewModel.Chats.FirstOrDefault(c => c.Name == Environment.GetEnvironmentVariable("WAFLUENT_TEST_CHAT")) is { } target)
                    ChatList.SelectedItem = target;
                await Task.Delay(1500);
                if (ViewModel.SelectedChat?.Messages.FirstOrDefault(m => m.Kind == MessageKind.Album) is { } album) OpenAlbum(album);
            };
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "menu")
            Messages.Loaded += async (_, _) => { await Task.Delay(3000); SelfTestMenu(); };
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "links")
            Messages.Loaded += async (_, _) => { await Task.Delay(4000); SelfTestLinks(); };
        // WAFLUENT_SELFTEST=poll: votes for the second option of the first poll after 6 s.
        // WAFLUENT_SELFTEST=typing: the open chat "types" after 3 s, then a reply arrives at 6 s.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "typing")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(3000);
                if (ViewModel.SelectedChat is not { } chat) return;
                chat.TypingText = "typing…";
                await Task.Delay(3000);
                ViewModel.SimulateIncoming(chat, "On my way! 🚗");
            };
        // WAFLUENT_SELFTEST=stickers: opens the sticker panel with placeholder items after 3 s.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "stickers")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(3000);
                Stickers_Click(StickerButton, new RoutedEventArgs());
                var pictures = Directory.GetFiles(@"C:\Windows\Web\Screen", "*.jpg").Take(6).ToList();
                var items = pictures.Select((p, i) => new StickerDto("sample", $"s{i}", 512, 512, p,
                    $"sample-{i}", 0, null, false, false, false, null)).ToList();
                _stickerPanel?.SetItems(items[..2], items[2..]);
            };
        // WAFLUENT_SELFTEST=gifs: the GIF side's trending, with WAFLUENT_GIPHY or a giphy.key on disk.
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "gifs")
            Messages.Loaded += async (_, _) =>
            {
                await Task.Delay(3000);
                Stickers_Click(StickerButton, new RoutedEventArgs());
                _stickerPanel!.GiphyKey = Environment.GetEnvironmentVariable("WAFLUENT_GIPHY") ?? Services.Giphy.Key();
                _stickerPanel.ShowTab(gifs: true);
            };
        var pollTestDone = false;
        if (Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST") == "poll")
            Messages.Loaded += async (_, _) =>
            {
                if (pollTestDone) return;   // Loaded can fire more than once
                pollTestDone = true;
                await Task.Delay(6000);
                var log = Path.Combine(Path.GetTempPath(), "wafluent-selftest.txt");
                if (ViewModel.SelectedChat?.Messages.FirstOrDefault(m => m.Kind == MessageKind.Poll) is { } poll)
                {
                    ViewModel.VotePoll(poll.PollOptions[1]);
                    var after = ViewModel.SelectedChat.Messages.First(m => m.Id == poll.Id);
                    var index = ViewModel.SelectedChat.Messages.IndexOf(after);
                    var before = Messages.TryGetElement(index) as FrameworkElement;
                    var line = $"voted; replaced: {!ReferenceEquals(after, poll)}; selected now: {string.Join(",", after.PollOptions.Where(o => o.Selected).Select(o => o.Name))}; " +
                               $"element right after: {before?.GetHashCode()} context is new: {ReferenceEquals(before?.DataContext, after)} is old: {ReferenceEquals(before?.DataContext, poll)}";
                    await Task.Delay(500);
                    var later = Messages.TryGetElement(index) as FrameworkElement;
                    line += $"; 500 ms later: {later?.GetHashCode()} context is new: {ReferenceEquals(later?.DataContext, after)}, tag is new: {ReferenceEquals(later?.Tag, after)}";
                    File.WriteAllText(log, $"{DateTime.Now:HH:mm:ss.fff} " + line);
                }
                else File.WriteAllText(log, $"no poll; chat {ViewModel.SelectedChat?.Name}");
            };
#endif
        Closed += (_, _) =>
        {
            _call?.Close();
            _core?.Dispose();
            Helpers.TempCache.Clear();   // the pictures the app showed are not left in %TEMP%
        };

        if (_core is not null)
        {
            if (!CoreClient.IsAvailable)
                ViewModel.ReportError(Helpers.Loc.T("text.theWhatsappConnectionIsMissing", CoreClient.ExecutablePath));
            else
                try { _core.Start(); SendDownloads(); }
                catch (Exception e) { ViewModel.ReportError(Helpers.Loc.T("text.couldntStartTheWhatsappConnection", e.Message)); }
        }
    }

    /// <summary>Windows woke from suspend: the socket died silently while asleep and the core's
    /// keepalive needs minutes to notice. Ask for an immediate reconnect (skipping the backoff)
    /// whenever there is a live session to reconnect; the event arrives on a system thread.</summary>
    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode != Microsoft.Win32.PowerModes.Resume) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ViewModel.State is ConnectionState.Connecting or ConnectionState.Syncing or ConnectionState.Connected)
                _core?.Reconnect();
        });
    }

    private async void Logout_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = Helpers.Loc.T("text.logOutQuestion"),
            Content = Helpers.Loc.T("text.wAFluentWillBeUnlinked"),
            PrimaryButtonText = Helpers.Loc.T("text.logOut"),
            CloseButtonText = Helpers.Loc.T("text.cancel"),
            DefaultButton = ContentDialogButton.None,
        };
        DangerButtons(dialog);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        ViewModel.Logout();
        Nav.SelectedItem = Nav.MenuItems[0];
    }

    /// <summary>`--theme light` / `--theme dark` forces a theme (handy for checking both).</summary>
    private void ApplyThemeArgument()
    {
        var args = Environment.GetCommandLineArgs();
        var i = Array.IndexOf(args, "--theme");
        if (i < 0 || i + 1 >= args.Length) return;
        Root.RequestedTheme = args[i + 1].Equals("light", StringComparison.OrdinalIgnoreCase) ? ElementTheme.Light : ElementTheme.Dark;
        _themeFromArgs = true;   // wins over Settings → Theme for this run
    }

    // ───────────── Rail + chat list ─────────────

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (ListTitle is null) return;   // initial IsSelected fires during InitializeComponent
        var section = (args.SelectedItem as NavigationViewItem)?.Tag as string ?? "Chats";
        var isList = section is "Chats" or "Archived";   // both are the chat list, filtered
        var isStarred = section == "Starred";
        var isSettings = section == "Settings";

        ListTitle.Text = section switch
        {
            "Starred" => Helpers.Loc.T("rail.starred"),
            "Archived" => Helpers.Loc.T("text.archived"),
            "Chats" => Helpers.Loc.T("rail.chats"),
            "Calls" => Helpers.Loc.T("rail.calls"),
            "Status" => Helpers.Loc.T("rail.status"),
            "Channels" => Helpers.Loc.T("rail.channels"),
            "Settings" => Helpers.Loc.T("rail.settings"),
            "Profile" => Helpers.Loc.T("rail.profile"),
            _ => section,
        };
        ViewModel.ShowArchived = section == "Archived";
        if (isStarred) ViewModel.LoadStarred();

        ListActions.Visibility = section == "Chats" ? Visibility.Visible : Visibility.Collapsed;
        ShowCalls(section == "Calls");
        ShowStatus(section == "Status");
        ShowChannels(section == "Channels");
        SearchBox.Visibility = isList ? Visibility.Visible : Visibility.Collapsed;
        FilterChips.Visibility = section == "Chats" ? Visibility.Visible : Visibility.Collapsed;
        if (section == "Archived" && ViewModel.Filter != ChatFilter.All) SetFilter(ChatFilter.All);
        ChatList.Visibility = isList ? Visibility.Visible : Visibility.Collapsed;
        StarredList.Visibility = isStarred ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanel.Visibility = isSettings ? Visibility.Visible : Visibility.Collapsed;
        if (isSettings) ShowPlaybackHelp();
        var isProfile = section == "Profile" && (ViewModel.IsLive || ViewModel.SelfName.Length > 0);
        ProfilePanel.Visibility = isProfile ? Visibility.Visible : Visibility.Collapsed;
        if (isProfile)
        {
            ProfileAvatar.DisplayName = ViewModel.SelfName;
            ProfileAvatar.Source = ViewModel.SelfAvatarPath;
            ProfileName.Text = ViewModel.SelfName.Length > 0 ? ViewModel.SelfName : Helpers.Loc.T("text.you");
            ProfilePhone.Text = ViewModel.SelfPhone.Length > 0 ? "+" + ViewModel.SelfPhone.TrimStart('+') : "";
            LogoutButton.Visibility = ViewModel.IsLive ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateSectionPlaceholder(section);
    }

    /// <summary>The "nothing here" message: other sections, an empty Archived or Starred list.</summary>
    private void UpdateSectionPlaceholder(string section)
    {
        var empty = section switch
        {
            "Chats" or "Settings" or "Calls" or "Status" or "Channels" => false,
            "Profile" => ProfilePanel.Visibility != Visibility.Visible,
            "Archived" => ViewModel.ArchivedCount == 0,
            "Starred" => !ViewModel.HasStarred,
            _ => true,
        };
        SectionPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        (SectionPlaceholderIcon.Glyph, SectionPlaceholderText.Text) = section switch
        {
            "Starred" => (Glyphs.Star, Helpers.Loc.T("text.noStarredMessages")),
            "Archived" => (Glyphs.Archive, Helpers.Loc.T("text.noArchivedChats")),
            "Profile" => (Glyphs.Contact, Helpers.Loc.T("text.yourProfileAppearsHereOnceLinked")),
            _ => ("", ""),
        };
    }

    private void Search_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        ViewModel.SearchText = sender.Text;
        ChatList.SelectedItem = ViewModel.SelectedChat;
    }

    private void ChatList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Filtering can clear the ListView selection; keep the open conversation in that case.
        if (_syncingList || ChatList.SelectedItem is not Chat chat || chat == ViewModel.SelectedChat) return;
        ViewModel.SelectedChat = chat;
        ScrollToStart();
    }

    private Chat? _startedChat;        // the chat whose end (or band) the view was last put at
    private bool _scrolledThisChat;    // you have taken the scroll since that chat opened

    /// <summary>A chat opens at its "unread messages" band when it has one, else at the bottom.</summary>
    private void ScrollToStart()
    {
        var chat = ViewModel.SelectedChat;
        if (!ReferenceEquals(chat, _startedChat))
        {
            (_startedChat, _scrolledThisChat) = (chat, false);
        }
        else if (_scrolledThisChat && MessagesScroller.ScrollableHeight > 0
                 && MessagesScroller.ScrollableHeight - MessagesScroller.VerticalOffset > MessagesScroller.ViewportHeight / 2)
        {
            // The chat you're already reading was handed over again (its messages came back a second
            // time), and you're a good way up it: it stays where you left it, instead of going back to
            // the end under your scroll. A settle's few pixels don't count — the end is still wanted.
            return;
        }
        // A scroll begun in the chat you left doesn't carry into this one. The wheel's glide is
        // dropped, and a gesture still in flight — a trackpad's two fingers, whose momentum the scroll
        // view works out for itself and never reports as a wheel event — is cancelled where it is
        // being tracked, on the scroll view and on the rows beneath the pointer; without that, this
        // same view, with another chat's rows in it, is carried on by an interaction begun on the last.
        SmoothScroll.Halt(MessagesScroller);
        MessagesScroller.CancelDirectManipulations();
        (MessagesScroller.Content as UIElement)?.CancelDirectManipulations();

        if (ViewModel.UnreadDividerIndex < 0)
        {
            ScrollToBottom();
            return;
        }
        // At the band, not the end: no hold, and the jump to it isn't the pointer's doing.
        _holdBottomUntil = default;
        _landingUntil = DateTime.Now.AddMilliseconds(250);
        _ignoreScrollUntil = DateTime.Now.AddMilliseconds(800);
        // The first go runs now, before the frame draws: queued for a later turn, the chat was drawn
        // at the position it had in the one you left, then went down to the band.
        Jump(2);
        void Jump(int triesLeft)
        {
            var index = ViewModel.UnreadDividerIndex;
            if (index < 0) return;
            MessagesScroller.UpdateLayout();
            var band = Messages.GetOrCreateElement(index);
            band.UpdateLayout();
            band.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.1, AnimationDesired = false });
            // rows measured on the way settle the position
            if (triesLeft > 0) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => Jump(triesLeft - 1));
        }
    }

    // ───────────── Calls ─────────────

    private void VoiceCall_Click(object sender, RoutedEventArgs e) => StartCall(video: false);

    private void VideoCall_Click(object sender, RoutedEventArgs e) => StartCall(video: true);

    // ───────────── Composer ─────────────

    private void ComposerBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateShortcodes();
        UpdateMentions();
        UpdateLinkCard();
        var hasText = ComposerBox.Text.Trim().Length > 0;
        // A draft put back on opening its chat isn't typing.
        if (_restoredDraft is { } restored && ComposerBox.Text == restored) _restoredDraft = null;
        else ViewModel.ComposerEdited(hasText);
        SendButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        MicGroup.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ComposerBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // The @mention and :shortcode: lists get ↑ ↓ Enter Tab Esc first.
        if (MentionKey(e.Key) || ShortcodeKey(e.Key))
        {
            e.Handled = true;
            return;
        }
        // Editing: Esc stops; ↑ in an empty composer edits your latest message (like Discord).
        if (e.Key == VirtualKey.Escape && _editing is not null)
        {
            CancelEdit();
            e.Handled = true;
            return;
        }
        if (e.Key == VirtualKey.Up && ComposerBox.Text.Length == 0 && _editing is null && LatestEditable() is { } latest)
        {
            BeginEdit(latest);
            e.Handled = true;
            return;
        }
        // Esc drops the quote; Enter sends; Shift+Enter inserts a new line.
        if (e.Key == VirtualKey.Escape && ViewModel.IsReplying)
        {
            ViewModel.CancelReply();
            e.Handled = true;
            return;
        }
        if (e.Key != VirtualKey.Enter) return;
        var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
        if (shift.HasFlag(CoreVirtualKeyStates.Down)) return;
        e.Handled = true;
        SendCurrent();
    }

    private void Send_Click(object sender, RoutedEventArgs e) => SendCurrent();

    private void SendCurrent()
    {
        if (_editing is not null)
        {
            SaveEdit();
            return;
        }
        if (!ViewModel.Send(ComposerBox.Text, _mentions, ReadyLinkCard(), EveryoneInOpenChat())) return;
        _mentions.Clear();
        ResetLinkCard();
        ViewModel.StopTyping();
        ComposerBox.Text = "";
        ComposerBox.Focus(FocusState.Programmatic);
        ScrollToBottom();
    }

    // ───────────── Helpers ─────────────

    private DateTime _ignoreScrollUntil;

    /// <summary>
    /// The view has been taken off the end: a gesture (a trackpad's two fingers, a touch pan), a key,
    /// or a scroll animated to an older message. The end stops being held there — otherwise every row
    /// that measures in below pulls the view back down. Judged from the move being an intermediate
    /// one: our own pins are instant, and so never are, while the layout measuring rows does move the
    /// offset with the extent and must not be read as a scroll.
    /// </summary>
    private void Taken()
    {
        _scrolledThisChat = true;
        if (_holdBottomUntil == default) return;
        _holdBottomUntil = default;
    }

    /// <summary>
    /// A jump to the end is on its way, and its own travel is reported as an intermediate move too —
    /// from where the chat you left had been scrolled to the new chat's end — so for this long after
    /// one it isn't read as the pointer taking the view.
    /// </summary>
    private DateTime _landingUntil;

    /// <summary>Near the top of the conversation: fetch older messages.</summary>
    private void MessagesScroller_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        UpdateJumpDown();
        // Away from the end by more than a settle's few pixels, and moving of its own accord: yours.
        if (e.IsIntermediate && DateTime.Now >= _landingUntil
            && MessagesScroller.ScrollableHeight - MessagesScroller.VerticalOffset > 24) Taken();
        if (DateTime.Now < _ignoreScrollUntil) return;   // our own jump to the bottom
        // Within a screen and a half of the top: asked for while there is still something to read,
        // so the rows go in above the view instead of being seen arriving at its edge.
        if (MessagesScroller.ScrollableHeight > 0 && MessagesScroller.VerticalOffset < MessagesScroller.ViewportHeight * 1.5)
            ViewModel.LoadOlder(ViewModel.SelectedChat);
    }

    private DateTime _holdBottomUntil;
    private bool _holdBottomWired;

    /// <summary>Where the view is owed a move to, after rows went in above it: there, from there.</summary>
    private (double To, double From)? _keepView;

    /// <summary>Moves asked for after rows went in above: how many, how many needed asking twice, worst shortfall (self-test).</summary>
    internal static int KeepTries, KeepRetries;
    internal static double KeepShort;

    /// <summary>
    /// A page of older history went in above the conversation (Controls/ChatLayout.cs says by how
    /// much): the view moves down by the room those rows take, so the messages that were on screen
    /// stay on screen. Without it the list grew above a view that stayed put, and what the eye was
    /// left looking at was the new page — every one of its rows built, measured and arranged for a
    /// frame it was about to be scrolled out of, and the place being read lost.
    /// </summary>
    private void RowsWentInAbove(double grew)
    {
        if (grew <= 0.5 || double.IsInfinity(grew)) return;
        var was = MessagesScroller.VerticalOffset;
        _keepView = (was + grew, was);
        KeepView(false);
    }

    /// <summary>Moves the view to where the rows above want it, and asks again if it didn't take.</summary>
    private void KeepView(bool again)
    {
        if (_keepView is not { } owed) return;
        // Somebody moved the view themselves since: it's theirs now, not the page's.
        if (Math.Abs(MessagesScroller.VerticalOffset - owed.From) > 1)
        {
            _keepView = null;
            return;
        }
        var to = Math.Min(owed.To, MessagesScroller.ScrollableHeight);
        KeepTries++;
        MessagesScroller.ChangeView(null, to, null, disableAnimation: true);
        var short_ = Math.Abs(MessagesScroller.VerticalOffset - to);
        if (short_ < 0.5)
        {
            _keepView = null;
            return;
        }
        KeepShort = Math.Max(KeepShort, short_);
        if (!again) KeepRetries++;
        // The scroll view can't always be moved in the pass it is measuring in: ask again.
        if (!again) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => KeepView(true));
    }
    /// <summary>
    /// The jumps in <see cref="ScrollToBottom"/> land on the end as it measures then. Rows that grow
    /// afterwards (a photo decoded, a link's card arriving, rows above the view measured for real)
    /// left the view short of it, the last message cut off. So for a moment after, whenever the
    /// conversation's height changes it goes to the end again, unless you've scrolled yourself.
    /// </summary>
    private void HoldBottom()
    {
        _holdBottomUntil = DateTime.Now.AddMilliseconds(1500);
        if (_holdBottomWired) return;
        _holdBottomWired = true;

        // Taken again in the same pass the height changed in, so the frame that draws it is already
        // at the end: queued for a later turn, the pass in between was drawn short of the end, and
        // the one after put it back — the conversation rose a frame and dropped the next.
        void Settle()
        {
            if (DateTime.Now > _holdBottomUntil) return;
            Pin();
            // The scroll view can't always be moved in the pass it is measuring in: ask again.
            if (MessagesScroller.ScrollableHeight - MessagesScroller.VerticalOffset > 1)
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, Pin);
        }
        void Pin()
        {
            if (DateTime.Now > _holdBottomUntil) return;   // released since it was asked for
            if (MessagesScroller.ScrollableHeight - MessagesScroller.VerticalOffset <= 1) return;
            _ignoreScrollUntil = DateTime.Now.AddMilliseconds(800);
            MessagesScroller.ChangeView(null, MessagesScroller.ScrollableHeight, null, disableAnimation: true);
        }
        if (MessagesScroller.Content is FrameworkElement content) content.SizeChanged += (_, _) => Settle();
        MessagesScroller.SizeChanged += (_, _) => Settle();   // the composer growing, the reply bar opening

        // For a mouse's wheel, a press on the conversation (the bar, a drag) or a key. A trackpad's
        // two fingers raise none of these: those are read off the view itself, above.
        Root.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, _) => Taken()), handledEventsToo: true);
        MessagesScroller.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => Taken()), handledEventsToo: true);
        MessagesScroller.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, _) => Taken()), handledEventsToo: true);
    }

    private void ScrollToBottom()
    {
        HoldBottom();
        _landingUntil = DateTime.Now.AddMilliseconds(250);
        _ignoreScrollUntil = DateTime.Now.AddMilliseconds(800);
        // The end is reached now, in this turn, so the frame that first draws the conversation is
        // already there: queued for a later turn, a chat you had just opened was drawn where the
        // previous one had been scrolled, then snapped to the end a few milliseconds later.
        // Rows measured on the way down can still make the list taller than guessed, so check
        // again until it's settled.
        Jump(3);
        void Jump(int triesLeft)
        {
            if (DateTime.Now > _holdBottomUntil) return;   // you've taken the scroll: the end can wait
            MessagesScroller.UpdateLayout();
            MessagesScroller.ChangeView(null, MessagesScroller.ScrollableHeight, null, disableAnimation: true);
            MessagesScroller.UpdateLayout();
            if (triesLeft > 0 && MessagesScroller.ScrollableHeight - MessagesScroller.VerticalOffset > 1)
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => Jump(triesLeft - 1));
        }
    }
}
