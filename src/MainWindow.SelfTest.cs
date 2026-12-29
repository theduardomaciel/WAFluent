using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WhatsAppNative.Controls;
using WhatsAppNative.Helpers;
using WhatsAppNative.Models;
using WhatsAppNative.Services;

namespace WhatsAppNative;

/// <summary>
/// The conversation's scroll self-test: what a frame costs while it is scrolled, and what that
/// frame's time went on.
///
/// The report it writes has to say where the time goes, not only that a frame was slow: a frame
/// that took 150 ms because the layout built thirty rows, and a frame that took 150 ms because
/// the view model read front to back through a page, are different problems. So each frame is
/// sampled against three sets of instruments — Controls/ChatLayout.cs (every pass: the rows it
/// arranged, how many of those it had to build, what getting and measuring those rows cost, and
/// the pass's own measure then arrange), ViewModels/MainViewModel.cs (every page taken in:
/// making the messages, putting them in front of the rest, re-reading the runs) and
/// Helpers/PhotoCache.cs (pictures decoded against taken from the cache) — and the three are
/// reported beside the frame's own length.
///
/// WAFLUENT_SELFTEST=scroll-live  the chat as it opens (its first page loaded)
/// WAFLUENT_SELFTEST=scroll-long  the same, after history is loaded first: pages and pages of
///                                it, which is the state that grows while you keep scrolling up
/// WAFLUENT_TEST_ROWS             how many rows the long one loads before it starts (2000 by
///                                default; the chat's own limit or a minute's wait ends it early)
///
/// The chat is the one named in %TEMP%\wafluent-test-chat.txt; the report goes to
/// %TEMP%\wafluent-selftest.txt. Both modes exist in optimized builds too: DEBUG's timings are
/// not what an optimized build does, so the report says which one it was written by.
///
/// What it does on screen: opens that chat, then turns the view up a long way, back down a little,
/// and repeats — without a wheel, so a run is the same every time — while nothing else touches
/// the window. It ends by selecting nothing and leaving the report behind.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>One frame, and what its time went on. All the millisecond figures are inside it.</summary>
    private struct FrameSample
    {
        public double Ms;
        public int Prepared;      // rows the repeater prepared (ElementPrepared) in this frame
        public int Passes;        // layout passes that finished in it
        public int Arranged;      // rows those passes arranged between them
        public int Built;         // rows those passes had to build rather than got handed back
        public double GetMs;      // getting those rows' elements (the template and its bindings)
        public double RowMs;      // measuring those rows
        public double MeasureMs;  // the measure passes entire (the two above are inside it)
        public double ArrangeMs;  // the arrangement that followed
        public double PageMs;     // a page of older messages taken in by the view model
        public double GcMs;       // time the GC had the process paused inside this frame
        public double AllocMb;    // managed bytes this frame allocated
        public double PassAllocMb; // of those, inside the layout's measure passes
        public double BlankPx;    // the viewport the rows leave uncovered once the frame is drawn
        public int Moved;         // passes in it that moved the view because rows went in above
        public int Rows;          // rows in the conversation at that point
        public int Gen2;          // gen2 collections that finished inside this frame
    }

    /// <summary>
    /// What the process holds, as the report reads it: the managed heap, the large object heap in
    /// it, what the process has private, and what it has resident. Read from the process counters
    /// rather than from the GC alone, so a native side that never gives bytes back shows up too.
    /// </summary>
    private readonly record struct Footprint(long Heap, long Loh, long Private, long Resident, int Gen2, int Gen0, long Allocated)
    {
        private static readonly System.Diagnostics.Process Me = System.Diagnostics.Process.GetCurrentProcess();

        public static Footprint Now()
        {
            Me.Refresh();
            var memory = GC.GetGCMemoryInfo();
            return new Footprint(
                GC.GetTotalMemory(false),
                memory.GenerationInfo[3].SizeAfterBytes,
                Me.PrivateMemorySize64,
                Me.WorkingSet64,
                GC.CollectionCount(2),
                GC.CollectionCount(0),
                GC.GetTotalAllocatedBytes());
        }

        /// <summary>The line the reports print it on, with /s rates against a moment before it.</summary>
        public string Line(Footprint before, double seconds) =>
            $"heap {Mb(Heap):0.0} MB (LOH {Mb(Loh):0.0}), private {Mb(Private):0.0} MB, working set {Mb(Resident):0.0} MB, "
            + $"gen2 {(Gen2 - before.Gen2) / seconds:0.00}/s ({(Gen2 - before.Gen2)} in {seconds:0} s), gen0 {(Gen0 - before.Gen0) / seconds:0.00}/s, "
            + $"allocated {(Allocated - before.Allocated) / 1048576.0:0.0} MB";

        public static double Mb(long bytes) => bytes / 1048576.0;
    }

    internal async Task ScrollReportAsync(bool longHistory)
    {
        var lines = new List<string>();
        void Save() => File.WriteAllLines(Path.Combine(Path.GetTempPath(), "wafluent-selftest.txt"), lines);

        var idFile = Path.Combine(Path.GetTempPath(), "wafluent-test-chat.txt");
        if (!File.Exists(idFile))
        {
            lines.Add($"no chat: {idFile} is missing (one line, the chat's id)");
            Save();
            return;
        }
        var id = File.ReadAllText(idFile).Trim();
        for (var i = 0; i < SetupWait * 2 && ViewModel.ChatById(id) is null; i++) await Task.Delay(500);
        if (ViewModel.ChatById(id) is not { } chat)
        {
            lines.Add("the chat isn't listed");
            Save();
            return;
        }
        ViewModel.SelectedChat = chat;
        await Task.Delay(7000);
        Helpers.AnimatedWebp.DecodeClock = System.Diagnostics.Stopwatch.StartNew();

        if (longHistory) await LoadHistoryAsync(chat, lines);

        // How far past the viewport the list realizes and keeps rows: its cache, in viewports.
        if (double.TryParse(Environment.GetEnvironmentVariable("WAFLUENT_TEST_CACHE"), out var cacheLength))
            Messages.VerticalCacheLength = cacheLength;

        // Start from the end of the conversation, the way it is read.
        MessagesScroller.ChangeView(null, MessagesScroller.ScrollableHeight, null, disableAnimation: true);
        await Task.Delay(1200);

        var rowsBefore = chat.Messages.Count;
        var frames = new List<FrameSample>();
        var prepared = 0;
        void Prepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs e) => prepared++;
        Messages.ElementPrepared += Prepared;
        // Sticker frames actually shown: each was a decoder frame and a composite while playing.
        var shown = 0;
        void Presented(Microsoft.UI.Xaml.Controls.Image _) => shown++;
        Helpers.AnimatedWebp.Presented += Presented;
        // The still's load, split where the app splits it: the stat, then the bitmap it makes.
        var (stillLoads, stillExists, stillExistsMax, stillBitmap, stillBitmapMax) = (0, 0.0, 0.0, 0.0, 0.0);
        void LoadTimed(double exists, double bitmap)
        {
            stillLoads++;
            stillExists += exists; stillExistsMax = Math.Max(stillExistsMax, exists);
            stillBitmap += bitmap; stillBitmapMax = Math.Max(stillBitmapMax, bitmap);
        }
        Controls.StickerView.LoadTimed += LoadTimed;
        // What the eye can see, for the layout's report: the realization rect is this plus cache.
        void ViewportMoved(object? _, ScrollViewerViewChangedEventArgs __) =>
            ChatLayout.Viewport = (MessagesScroller.VerticalOffset, MessagesScroller.ViewportHeight);
        ChatLayout.Viewport = (MessagesScroller.VerticalOffset, MessagesScroller.ViewportHeight);
        MessagesScroller.ViewChanged += ViewportMoved;

        // The instruments, empty, from before the first frame that is counted.
        ChatLayout.Passes = [];
        ChatLayout.Profile = [];
        ChatLayout.ProfileFrom = System.Diagnostics.Stopwatch.GetTimestamp();
        ChatLayout.Told = [];
        ViewModels.MainViewModel.PageLog = [];
        var (decoded, hits, misses) = (PhotoCache.Decoded, PhotoCache.Hits, PhotoCache.Misses);

        var passAt = 0;
        var pageAt = 0;
        long last = 0;
        var paused = GC.GetTotalPauseDuration();
        var allocated = GC.GetTotalAllocatedBytes();
        var gen2At = GC.CollectionCount(2);
        EventHandler<object> read = (_, _) =>
        {
            var tick = System.Diagnostics.Stopwatch.GetTimestamp();
            if (last != 0)
            {
                var sample = new FrameSample { Ms = System.Diagnostics.Stopwatch.GetElapsedTime(last, tick).TotalMilliseconds, Prepared = prepared, Rows = chat.Messages.Count };
                var pause = GC.GetTotalPauseDuration();
                sample.GcMs = (pause - paused).TotalMilliseconds;
                paused = pause;
                var allocatedNow = GC.GetTotalAllocatedBytes();
                sample.AllocMb = (allocatedNow - allocated) / 1048576.0;
                allocated = allocatedNow;
                var gen2Now = GC.CollectionCount(2);
                sample.Gen2 = gen2Now - gen2At;
                gen2At = gen2Now;
                var passes = ChatLayout.Passes!;
                for (; passAt < passes.Count; passAt++)
                {
                    var pass = passes[passAt];
                    sample.Passes++;
                    sample.Arranged += pass.Rows;
                    sample.Built += pass.Built;
                    sample.GetMs += pass.GetMs;
                    sample.RowMs += pass.RowMs;
                    sample.MeasureMs += pass.MeasureMs;
                    sample.ArrangeMs += pass.ArrangeMs;
                    sample.PassAllocMb += pass.AllocBytes / 1048576.0;
                    if (pass.Moved) sample.Moved++;
                }
                // What the eye would find empty after this frame: the rows placed against the
                // viewport as it stands, not the rect the passes were handed (which lags a step).
                var viewportTop = MessagesScroller.VerticalOffset;
                var viewportHeight = MessagesScroller.ViewportHeight;
                var totalHeight = MessagesScroller.ScrollableHeight;
                sample.BlankPx = viewportTop > 1 && viewportTop + viewportHeight < totalHeight - 1
                    && Messages.Layout is ChatLayout layout ? layout.BlankIn(viewportTop, viewportHeight) : 0;
                var pages = ViewModels.MainViewModel.PageLog!;
                for (; pageAt < pages.Count; pageAt++) sample.PageMs += pages[pageAt].TotalMs;
                frames.Add(sample);
            }
            prepared = 0;
            last = tick;
        };
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += read;
        var heldFrom = Footprint.Now();
        var scrollBegan = DateTime.UtcNow;

        // A file that says the scrolling has begun, so a profiler outside the app can attach at
        // that moment instead of tracing the whole launch (most of the bytes are in the launch).
        var marker = Path.Combine(Path.GetTempPath(), "wafluent-scrolling.txt");
        File.WriteAllText(marker, $"{Environment.ProcessId} {scrollBegan:O} {chat.Messages.Count} rows\n");
        var pullPages = Environment.GetEnvironmentVariable("WAFLUENT_TEST_PAGES") is not "0";

        // Up a long way, back down a little, again: the way it is read when it stutters.
        for (var cycle = 0; cycle < 3; cycle++)
        {
            for (var notch = 0; notch < 40; notch++)
            {
                SmoothScroll.Nudge(MessagesScroller, -110);
                // A page of older history lands mid-scroll, the way it does at the top — unless
                // WAFLUENT_TEST_PAGES=0, which keeps the scroll in the middle of what is loaded.
                if (pullPages && notch % 12 == 11) ViewModel.LoadOlder(chat, 300);
                await Task.Delay(60);
            }
            for (var notch = 0; notch < 10; notch++)
            {
                SmoothScroll.Nudge(MessagesScroller, 110);
                await Task.Delay(60);
            }
        }
        await Task.Delay(2500);   // the last stickers in the window keep playing a moment
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= read;
        Messages.ElementPrepared -= Prepared;
        Helpers.AnimatedWebp.Presented -= Presented;
        MessagesScroller.ViewChanged -= ViewportMoved;
        Controls.StickerView.LoadTimed -= LoadTimed;
        var scrolled = (DateTime.UtcNow - scrollBegan).TotalSeconds;

        // ───────── The report ─────────

        lines.Add($"mode {(longHistory ? "scroll-long" : "scroll-live")}; {Build()} build");
        lines.Add($"{chat.Messages.Count} rows ({chat.Messages.Count(m => m.Kind != MessageKind.DateDivider)} messages), "
                  + $"was {rowsBefore} when the scroll began; history complete: {chat.HistoryComplete}; "
                  + $"{ViewModels.MainViewModel.PageLog!.Count} page(s) taken in while scrolling; "
                  + $"{ChatLayout.Told!.Count} change(s) of the source told to the layout");
        // What the source said, in its own words: an Add of a whole page at 0 and a Reset are
        // different work for whatever is bound to the list.
        if (ChatLayout.Told is { Count: > 0 } raised)
            lines.Add($"  told: {string.Join("; ", raised.GroupBy(t => t).OrderByDescending(g => g.Count()).Take(8).Select(g => $"{g.Key} ×{g.Count()}"))}");

        var times = frames.Select(f => f.Ms).OrderBy(x => x).ToList();
        if (times.Count == 0)
        {
            lines.Add("no frames were recorded");
            Save();
            return;
        }
        lines.Add($"{frames.Count} frames over {scrolled:0.0} s: median {P(times, 0.5):0.0} ms, p90 {P(times, 0.90):0.0}, p95 {P(times, 0.95):0.0}, "
                  + $"max {times[^1]:0}; over 16.7 ms: {frames.Count(f => f.Ms > 16.7)}, over 20: {frames.Count(f => f.Ms > 20)}, "
                  + $"over 33: {frames.Count(f => f.Ms > 33)}, over 50: {frames.Count(f => f.Ms > 50)}");

        // What the process held, and what the collections cost: a frame's own GC time says
        // nothing about which generation paused it, so the frames that carried a gen2 collection
        // are counted apart from the rest. A gen2 pause is the one that stops the world for
        // milliseconds; a gen0 is cheap by design and mostly invisible.
        var heldTo = Footprint.Now();
        lines.Add($"memory: {heldTo.Line(heldFrom, scrolled)}");
        var collected = frames.Where(f => f.Gen2 > 0).ToList();
        var quiet = frames.Where(f => f.Gen2 == 0).ToList();
        lines.Add($"  collections: {collected.Count} frame(s) carried a gen2 ({(collected.Count == 0 ? 0 : collected.Average(f => f.GcMs)):0.0} ms of GC in them on average, "
                  + $"{collected.Sum(f => f.GcMs) / Math.Max(1, scrolled):0.0} ms of every second); "
                  + $"{quiet.Count} frame(s) carried none ({(quiet.Count == 0 ? 0 : quiet.Average(f => f.GcMs)):0.0} ms of GC on average); "
                  + $"allocation rate {frames.Sum(f => f.AllocMb) / Math.Max(0.001, scrolled):0.0} MB a second");
        lines.Add($"  pictures held: {PhotoCache.HeldCount} decoded ({PhotoCache.HeldBytes / 1048576.0:0.0} MB)");

        // Where the time went. A frame is its measure pass, the arrange after it, and the rest;
        // and inside the measure pass, the rows it had to build, the rows it measured, and the
        // walk over the whole conversation that finds them.
        void Breakdown(string what, List<FrameSample> set)
        {
            if (set.Count == 0) return;
            var frame = set.Average(f => f.Ms);
            var measure = set.Average(f => f.MeasureMs);
            var get = set.Average(f => f.GetMs);
            var row = set.Average(f => f.RowMs);
            var arrange = set.Average(f => f.ArrangeMs);
            var page = set.Average(f => f.PageMs);
            var gc = set.Average(f => f.GcMs);
            var rest = frame - measure - arrange - page - gc;
            lines.Add($"  {what}: {set.Count} frames, mean {frame:0.0} ms = measure {measure:0.0} "
                      + $"(building rows {get:0.0} + measuring rows {row:0.0} + the walk {Math.Max(0, measure - get - row):0.0}) "
                      + $"+ arrange {arrange:0.0} + pages {page:0.0} + GC {gc:0.0} + the rest {rest:0.0}; "
                      + $"allocated {set.Average(f => f.AllocMb):0.00} MB a frame (of it {set.Average(f => f.PassAllocMb):0.00} in the layout passes)");
        }
        Breakdown("every frame", frames);
        Breakdown("over 20 ms", frames.Where(f => f.Ms > 20).ToList());
        Breakdown("over 33 ms", frames.Where(f => f.Ms > 33).ToList());
        Breakdown("over 50 ms", frames.Where(f => f.Ms > 50).ToList());

        // How many rows a pass builds, and what the pass that builds the most costs.
        var passes = ChatLayout.Passes!;
        var builds = passes.Select(p => (double)p.Built).OrderBy(x => x).ToList();
        if (builds.Count > 0)
            lines.Add($"passes: {passes.Count}; rows built per pass: median {P(builds, 0.5)}, p95 {P(builds, 0.95)}, max {builds[^1]}; "
                      + $"passes building over 8: {builds.Count(b => b > 8)}, over 20: {builds.Count(b => b > 20)}; "
                      + $"rows arranged per pass: median {P(passes.Select(p => (double)p.Rows).OrderBy(x => x).ToList(), 0.5)}; "
                      + $"of the rows built, {passes.Sum(p => p.Fresh)} were new elements and {passes.Sum(p => p.Swapped)} elements showing another message; "
                      + $"{passes.Sum(p => p.Known)} of them were rows whose height was already known");
        // Pages put in front of the view: the passes that stood down rather than build every row
        // of a page the view was about to be moved off.
        var shifted = passes.Count(p => p.Moved);
        if (shifted > 0)
            lines.Add($"  {shifted} pass(es) read the window as moved because rows went in above — they placed the rows that were already on screen and moved the view down by the room the new ones take");
        var idle = passes.Where(p => p.Built == 0).ToList();        var busy = passes.Where(p => p.Built > 0).ToList();
        if (idle.Count > 0 || busy.Count > 0)
            lines.Add($"  pass allocation: built 0 rows in {idle.Count} passes, mean {idle.Average(p => p.AllocBytes) / 1048576.0:0.000} MB each; "
                      + $"built >0 in {busy.Count}, mean {busy.Average(p => p.AllocBytes) / 1048576.0:0.000} MB each (mean {busy.Average(p => p.Built):0.0} rows, max {busy.Max(p => p.Built)})");
        // The passes that build many rows at once: how much of what they built is on screen, how
        // much is only in the list's cache around it, and what the pass was handed.
        if (passes.Count > 0)
        {
            var gaps = passes.Where(p => p.BlankPx > 5).ToList();
            var blanks = frames.Where(f => f.BlankPx > 5).ToList();
            var stood = frames.Where(f => f.Moved > 0).ToList();
            var after = frames.Where(f => f.Moved == 0).ToList();
            if (stood.Count > 0)
                lines.Add($"  of those frames, {stood.Count} held a pass that moved the view after rows went in above: their biggest gap was {(stood.Count == 0 ? 0 : stood.Max(f => f.BlankPx)):0} px "
                          + $"(mean {(stood.Count == 0 ? 0 : stood.Average(f => f.BlankPx)):0}); every other frame's biggest was {(after.Count == 0 ? 0 : after.Max(f => f.BlankPx)):0} px");
            lines.Add($"cache length {Messages.VerticalCacheLength:0.#} viewport(s): {blanks.Count} of {frames.Count} frames left a gap in the viewport "
                      + $"(max {(blanks.Count == 0 ? 0 : blanks.Max(f => f.BlankPx)):0} px, mean {(blanks.Count == 0 ? 0 : blanks.Average(f => f.BlankPx)):0} px); "
                      + $"rows built while already on screen: mean {passes.Average(p => (double)p.VisibleBuilt):0.0} a pass; "
                      + $"{gaps.Count} passes saw the rect fall short of the viewport");
        }
        foreach (var p in passes.Where(p => p.Built > 8).OrderByDescending(p => p.Built).Take(6))
            lines.Add($"  heavy pass: {p.Built} built of {p.Rows} arranged ({p.Fresh} new, {p.Swapped} swapped) — {p.Visible} in the viewport, {p.Buffered} only in the cache; "
                      + $"rect {p.RectY:0}..{p.RectY + p.RectH:0} px ({p.RectH:0} tall), viewport {p.ViewportY:0}..{p.ViewportY + p.ViewportH:0} px ({p.ViewportH:0} tall); "
                      + $"{p.Count} rows then, sums rebuilt: {p.Rebuilt}");
        foreach (var f in frames.OrderByDescending(f => f.Built).Take(5))
            lines.Add($"  biggest build: {f.Built} rows in {f.Passes} pass(es) of {f.Arranged} rows, frame {f.Ms:0.0} ms "
                      + $"(get {f.GetMs:0.0} + row measure {f.RowMs:0.0} inside a {f.MeasureMs:0.0} ms measure, arrange {f.ArrangeMs:0.0})");

        // The frames that were felt, with everything they spent it on.
        lines.Add("slowest frames:");
        foreach (var f in frames.OrderByDescending(f => f.Ms).Take(8))
            lines.Add($"  {f.Ms,6:0.0} ms: {f.Passes} pass(es), {f.Built} rows built (of {f.Arranged} arranged), {f.Prepared} prepared; "
                      + $"get {f.GetMs:0.0}, row measure {f.RowMs:0.0}, measure {f.MeasureMs:0.0}, arrange {f.ArrangeMs:0.0}, "
                      + $"page {f.PageMs:0.0}, GC {f.GcMs:0.0}, allocated {f.AllocMb:0.00} MB, rows {f.Rows}");

        // What a page of older messages costs to take in, section by section.
        var pages = ViewModels.MainViewModel.PageLog!;
        if (pages.Count > 0)
        {
            lines.Add($"pages taken in: {pages.Count}; mean total {pages.Average(p => p.TotalMs):0.0} ms "
                      + $"(make {pages.Average(p => p.ConvertMs):0.0} + put in front {pages.Average(p => p.PrependMs):0.0} "
                      + $"+ runs {pages.Average(p => p.RunsMs):0.0})");
            foreach (var (rows, fresh, convert, prepend, runs, total) in pages)
                lines.Add($"  page {rows} rows ({fresh} new): convert {convert:0.0} ms, prepend {prepend:0.0} ms, runs {runs:0.0} ms, total {total:0.0} ms");
        }

        // Rows that took real time to get or measure, by kind: what building one costs.
        var rowsTaken = ChatLayout.Profile!.Where(p => !p.Kind.StartsWith('#')).ToList();
        double Since(long at) => (at - ChatLayout.ProfileFrom) / (double)System.Diagnostics.Stopwatch.Frequency;
        if (rowsTaken.Count > 0)
            foreach (var group in rowsTaken.GroupBy(p => p.Kind).OrderByDescending(g => g.Sum(p => p.Get + p.Measure)).Take(10))
                lines.Add($"  row {group.Key}: {group.Count()} over 0.5 ms; get {group.Average(p => p.Get):0.0} ms "
                          + $"(max {group.Max(p => p.Get):0.0}), measure {group.Average(p => p.Measure):0.0} ms (max {group.Max(p => p.Measure):0.0}); "
                          + $"first at {group.Min(p => Since(p.At)):0.0} s into it");
        // Whether a row that took real time was the first of its kind to be built (the template's own
        // XAML being loaded, once) or whether rows of that kind keep costing the same afterwards.
        var dear = rowsTaken.Where(p => p.Get + p.Measure > 4).OrderByDescending(p => p.Get + p.Measure).ToList();
        if (dear.Count > 0)
        {
            lines.Add($"  rows over 4 ms to build: {dear.Count}, {dear.Count(p => Since(p.At) < 3)} of them in the first 3 s; the dearest:");
            foreach (var p in dear.Take(6))
                lines.Add($"    {p.Kind}: get {p.Get:0.0} + measure {p.Measure:0.0} ms, {Since(p.At):0.0} s into the scroll");
        }

        if (KeepTries > 0)
            lines.Add($"the view was moved down after rows went in above {KeepTries} time(s); {KeepRetries} needed asking again, worst shortfall {KeepShort:0} px");
        lines.Add($"pictures: {PhotoCache.Decoded - decoded} decoded, {PhotoCache.Hits - hits} taken from the cache, {PhotoCache.Misses - misses} asked for and not held");
        lines.Add($"sticker frames presented: {shown} ({shown / Math.Max(0.001, scrolled):0.0} a second)");
        var frameCount = Helpers.AnimatedWebp.WicFramesRead + Helpers.AnimatedWebp.WinRtFramesRead;
        var clock = Helpers.AnimatedWebp.DecodeClock;
        // Read and scale are the WIC path's halves, DecodeTicks is what WinRT's read cost: a run
        // that fell back part way through needs both, so the two are added.
        var decodeMs = Ticks(Helpers.AnimatedWebp.DecodeTicks
            + Helpers.AnimatedWebp.ReadTicks + Helpers.AnimatedWebp.ScaleTicks);
        lines.Add($"frames decoded: {Helpers.AnimatedWebp.WicFramesRead} through WIC, {Helpers.AnimatedWebp.WinRtFramesRead} through WinRT; "
                  + $"{Helpers.AnimatedWebp.WorkersOnWic} sticker(s) on WIC, {Helpers.AnimatedWebp.WorkersFallenBack} fell back; "
                  + $"decoding took {decodeMs:0} ms of the {scrolled:0.0} s of scrolling "
                  + $"({(frameCount == 0 ? 0 : decodeMs / frameCount):0.00} ms a frame, {(frameCount == 0 ? 0 : frameCount / Math.Max(0.001, scrolled)):0.0} frames a second)"
                  + (Helpers.AnimatedWebp.WicFramesRead == 0 ? "" : $"; of that, reading through WIC {Ticks(Helpers.AnimatedWebp.ReadTicks):0} ms and scaling {Ticks(Helpers.AnimatedWebp.ScaleTicks):0} ms"));
        Helpers.AnimatedWebp.DecodeClock = null;
        if (stillLoads > 0)
            lines.Add($"sticker stills: {stillLoads} loads, File.Exists {stillExists / stillLoads:0.00} ms mean (max {stillExistsMax:0.0}), "
                      + $"BitmapImage {stillBitmap / stillLoads:0.00} ms mean (max {stillBitmapMax:0.0})");
        lines.Add("native paths that ran:");
        lines.AddRange(Helpers.NativeAudit.Lines());
        Save();

        // Put every instrument back, so the app runs as it does without any of this.
        ChatLayout.Passes = null;
        ChatLayout.Profile = null;
        ChatLayout.Told = null;
        ViewModels.MainViewModel.PageLog = null;
    }

    /// <summary>Stopwatch ticks as milliseconds.</summary>
    private static double Ticks(long ticks) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    /// <summary>Which build wrote the report: the timings of one are not the timings of the other.</summary>
    private static string Build() =>
        typeof(MainWindow).Assembly.GetCustomAttributes(typeof(System.Diagnostics.DebuggableAttribute), false)
            is [System.Diagnostics.DebuggableAttribute { IsJITOptimizerDisabled: false }] ? "optimized" : "Debug";

    /// <summary>
    /// How long a run waits for the app to list the chat it wants, in seconds: 30 by default, or
    /// WAFLUENT_TEST_WAIT. A linked account syncs its history from the phone at launch, and on a
    /// big account that took longer than the old fixed wait, so the run said "the chat isn't listed"
    /// and measured nothing.
    /// </summary>
    private static int SetupWait =>
        int.TryParse(Environment.GetEnvironmentVariable("WAFLUENT_TEST_WAIT"), out var seconds) ? Math.Max(1, seconds) : 30;

    /// <summary>A quantile of an already sorted list.</summary>
    private static double P(List<double> sorted, double at) =>
        sorted.Count == 0 ? 0 : sorted[Math.Clamp((int)Math.Round(at * (sorted.Count - 1)), 0, sorted.Count - 1)];

    /// <summary>
    /// Loads the chat's history a page at a time, until it holds WAFLUENT_TEST_ROWS rows, the
    /// phone has nothing older, or a minute has gone by. The point is the state a conversation is
    /// in after scrolling up for a while: hundreds or thousands of rows behind the view.
    /// </summary>
    private async Task LoadHistoryAsync(Chat chat, List<string> lines)
    {
        var target = int.TryParse(Environment.GetEnvironmentVariable("WAFLUENT_TEST_ROWS"), out var want) ? want : 2000;
        var deadline = DateTime.UtcNow.AddSeconds(60);
        var stalled = 0;
        var seen = chat.Messages.Count;
        while (!chat.HistoryComplete && chat.Messages.Count < target && DateTime.UtcNow < deadline)
        {
            ViewModel.LoadOlder(chat, 300);
            for (var i = 0; i < 60 && chat.LoadingOlder; i++) await Task.Delay(50);
            await Task.Delay(100);
            if (chat.Messages.Count == seen)
            {
                if (++stalled >= 10) break;   // the phone isn't answering, or there is nothing older
            }
            else
            {
                stalled = 0;
                seen = chat.Messages.Count;
            }
        }
        lines.Add($"history: {chat.Messages.Count} rows loaded before scrolling (asked for {target}; complete: {chat.HistoryComplete})");
    }

    /// <summary>
    /// WAFLUENT_SELFTEST=churn: the crash reproducer. The chat named in the id file is opened and a
    /// little history loaded, then scrolled up and down in cycles while a second task forces a full
    /// GC with finalization every 150 ms — so a native object released by the finalizer thread while
    /// the UI thread is still using it is forced into the open, quickly, instead of once in a blue
    /// moon. Progress (and the native paths that ran) go to the file every second, so a crash says
    /// how far it got. WAFLUENT_TEST_SECS bounds it, 120 by default.
    /// </summary>
    internal async Task ChurnAsync()
    {
        var lines = new List<string>();
        void Save() => File.WriteAllLines(Path.Combine(Path.GetTempPath(), "wafluent-selftest.txt"), lines);

        // One chat from wafluent-test-chat.txt, or several (one id per line) from
        // wafluent-test-chats.txt to churn across chat switches, the way the crash shows up.
        var multiFile = Path.Combine(Path.GetTempPath(), "wafluent-test-chats.txt");
        var idFile = Path.Combine(Path.GetTempPath(), "wafluent-test-chat.txt");
        var ids = File.Exists(multiFile)
            ? File.ReadAllLines(multiFile).Select(l => l.Trim()).Where(l => l.Length > 0).ToList()
            : File.Exists(idFile) ? [File.ReadAllText(idFile).Trim()] : [];
        if (ids.Count == 0) { lines.Add($"no chat: {idFile} is missing"); Save(); return; }
        var chats = new List<Chat>();
        foreach (var id in ids)
        {
            for (var i = 0; i < SetupWait * 2 && ViewModel.ChatById(id) is null; i++) await Task.Delay(500);
            if (ViewModel.ChatById(id) is { } found) chats.Add(found);
            else lines.Add($"the chat isn't listed: {id}");
        }
        if (chats.Count == 0) { Save(); return; }
        var chat = chats[0];
        ViewModel.SelectedChat = chat;
        await Task.Delay(6000);
        foreach (var c in chats) await LoadHistoryAsync(c, lines);
        MessagesScroller.ChangeView(null, MessagesScroller.ScrollableHeight, null, disableAnimation: true);
        await Task.Delay(1000);

        var seconds = int.TryParse(Environment.GetEnvironmentVariable("WAFLUENT_TEST_SECS"), out var want) ? want : 120;
        lines.Add($"churn: {seconds} s, {chats.Count} chat(s) {string.Join(", ", chats.Select(c => c.Messages.Count + " rows"))}, a full GC with finalizers every 150 ms while scrolling");
        Save();
        var stop = DateTime.UtcNow.AddSeconds(seconds);
        var churning = true;
        var churn = Task.Run(async () =>
        {
            while (churning && DateTime.UtcNow < stop)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                await Task.Delay(150);
            }
        });
        var cycle = 0;
        while (DateTime.UtcNow < stop)
        {
            // Every cycle moves to the next chat, the way the crash shows up: change chats a lot
            // while scrolling up a little down and repeating.
            if (chats.Count > 1)
            {
                chat = chats[cycle % chats.Count];
                ViewModel.SelectedChat = chat;
                await Task.Delay(1200);
                MessagesScroller.ChangeView(null, MessagesScroller.ScrollableHeight, null, disableAnimation: true);
                await Task.Delay(300);
            }
            for (var notch = 0; notch < 30; notch++) { SmoothScroll.Nudge(MessagesScroller, -110); await Task.Delay(50); }
            for (var notch = 0; notch < 8; notch++) { SmoothScroll.Nudge(MessagesScroller, 110); await Task.Delay(50); }
            cycle++;
            lines.Add($"cycle {cycle}: chat {chats.IndexOf(chat)} {chat.Messages.Count} rows, offset {MessagesScroller.VerticalOffset:0}/{MessagesScroller.ScrollableHeight:0}, heap {GC.GetTotalMemory(false) / 1048576.0:0} MB, gen2 {GC.CollectionCount(2)}");
            Save();
        }
        churning = false;
        await churn;
        lines.Add("churn finished without crashing");
        lines.Add("native paths that ran:");
        lines.AddRange(Helpers.NativeAudit.Lines());
        Save();
    }

    /// <summary>
    /// WAFLUENT_SELFTEST=retained: does what a reader does over and over — changes chat, reads up,
    /// comes back — and then leaves the first chat alone, so what memory never comes back shows up
    /// as a number that climbs cycle after cycle. One line a cycle: the managed heap, the large
    /// object heap in it, private bytes and working set as the process reports them, gen2 rate and
    /// the pictures the cache holds. WAFLUENT_TEST_CYCLES is how many (6 by default),
    /// WAFLUENT_TEST_IDLE how many seconds the quiet at the end of each lasts (8).
    ///
    /// The last line is after a full, compacting collection with finalizers: what is still there
    /// afterwards is reachable rather than merely not yet collected, which is the difference
    /// between a cache filling up once and a leak.
    /// </summary>
    internal async Task RetainedAsync()
    {
        var lines = new List<string>();
        void Save() => File.WriteAllLines(Path.Combine(Path.GetTempPath(), "wafluent-selftest.txt"), lines);

        var multiFile = Path.Combine(Path.GetTempPath(), "wafluent-test-chats.txt");
        var idFile = Path.Combine(Path.GetTempPath(), "wafluent-test-chat.txt");
        var ids = File.Exists(multiFile)
            ? File.ReadAllLines(multiFile).Select(l => l.Trim()).Where(l => l.Length > 0).ToList()
            : File.Exists(idFile) ? [File.ReadAllText(idFile).Trim()] : [];
        if (ids.Count == 0) { lines.Add($"no chat: {idFile} is missing"); Save(); return; }
        var chats = new List<Chat>();
        foreach (var id in ids)
        {
            for (var i = 0; i < SetupWait * 2 && ViewModel.ChatById(id) is null; i++) await Task.Delay(500);
            if (ViewModel.ChatById(id) is { } found) chats.Add(found);
            else lines.Add($"the chat isn't listed: {id}");
        }
        if (chats.Count == 0) { Save(); return; }

        var cycles = int.TryParse(Environment.GetEnvironmentVariable("WAFLUENT_TEST_CYCLES"), out var wanted) ? Math.Max(1, wanted) : 6;
        var idle = int.TryParse(Environment.GetEnvironmentVariable("WAFLUENT_TEST_IDLE"), out var quiet) ? Math.Max(1, quiet) : 8;

        // Each chat is brought to the same depth first, so a cycle's scrolling stays inside what
        // is loaded: without this the first visit to a chat hit its top and pulled pages, and the
        // row count grew cycle after cycle, which is a chat getting bigger and not a leak.
        foreach (var c in chats)
        {
            ViewModel.SelectedChat = c;
            await Task.Delay(800);
            await LoadHistoryAsync(c, []);
        }
        ViewModel.SelectedChat = chats[0];
        await Task.Delay(4000);
        MessagesScroller.ChangeView(null, MessagesScroller.ScrollableHeight, null, disableAnimation: true);
        await Task.Delay(1500);

        var began = DateTime.UtcNow;
        var start = Footprint.Now();
        lines.Add($"mode retained; {Build()} build");
        lines.Add($"retained: {cycles} cycle(s) over {chats.Count} chat(s) {string.Join(", ", chats.Select(c => c.Messages.Count + " rows"))}, {idle} s of quiet at the end of each");
        lines.Add($"start: {start.Line(start, 1)}; pictures held: {PhotoCache.HeldCount} ({PhotoCache.HeldBytes / 1048576.0:0.0} MB)");
        Save();

        var reached = double.MaxValue;   // the closest to the top any cycle got: 0 would mean pages came in
        for (var cycle = 1; cycle <= cycles; cycle++)
        {
            foreach (var c in chats)
            {
                ViewModel.SelectedChat = c;
                await Task.Delay(900);
                // To the end of the chat and only a screen or so up from it: reading up to the
                // top is what asks for older pages (each visit pulled thousands of rows, so the
                // heap climbed with the chat rather than with anything being kept), and the
                // ScrollableHeight read here is the real one, several hundred rows of it.
                MessagesScroller.ChangeView(null, MessagesScroller.ScrollableHeight, null, disableAnimation: true);
                await Task.Delay(250);
                for (var notch = 0; notch < 10; notch++) { SmoothScroll.Nudge(MessagesScroller, -110); await Task.Delay(50); }
                for (var notch = 0; notch < 3; notch++) { SmoothScroll.Nudge(MessagesScroller, 110); await Task.Delay(50); }
                reached = Math.Min(reached, MessagesScroller.VerticalOffset);
            }
            // Back to the first chat, at its end, and left alone: this is what must not grow.
            ViewModel.SelectedChat = chats[0];
            MessagesScroller.ChangeView(null, MessagesScroller.ScrollableHeight, null, disableAnimation: true);
            await Task.Delay(idle * 1000);
            var now = Footprint.Now();
            lines.Add($"cycle {cycle}: {now.Line(start, (DateTime.UtcNow - began).TotalSeconds)}");
            lines.Add($"  rows {string.Join("+", chats.Select(c => c.Messages.Count))}, offset {MessagesScroller.VerticalOffset:0} of {MessagesScroller.ScrollableHeight:0} "
                      + $"(closest to the top {reached:0}); pictures held {PhotoCache.HeldCount} ({PhotoCache.HeldBytes / 1048576.0:0.0} MB), "
                      + $"decoded {PhotoCache.Decoded}, taken {PhotoCache.Hits}, missed {PhotoCache.Misses}");
            Save();
        }

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        await Task.Delay(1000);
        var after = Footprint.Now();
        lines.Add($"after a full GC: {after.Line(start, (DateTime.UtcNow - began).TotalSeconds)}");
        lines.Add($"pictures held after it: {PhotoCache.HeldCount} ({PhotoCache.HeldBytes / 1048576.0:0.0} MB)");
        lines.Add("holding still for 30 s, so a heap dump can say what is still there");
        Save();
        // Left alone, still holding what it holds: long enough for dotnet-gcdump to be attached
        // and say which types the bytes are, rather than only how many.
        await Task.Delay(30000);
    }

    /// <summary>
    /// WAFLUENT_SELFTEST=wic: the WIC decoder against the one the app used, on real sticker
    /// files, frame by frame. Nothing is scrolled and no chat is needed; the report goes to
    /// %TEMP%\wafluent-wic.txt. WAFLUENT_TEST_FILES is how many files (8 by default) and
    /// WAFLUENT_TEST_FRAMES how many frames of each (6).
    /// </summary>
    internal async Task WicReportAsync()
    {
        var lines = new List<string>();
        void Save() => File.WriteAllLines(Path.Combine(Path.GetTempPath(), "wafluent-wic.txt"), lines);
        var media = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WAFluent", "media");
        var many = int.TryParse(Environment.GetEnvironmentVariable("WAFLUENT_TEST_FILES"), out var f) ? f : 8;
        var depth = int.TryParse(Environment.GetEnvironmentVariable("WAFLUENT_TEST_FRAMES"), out var d) ? d : 6;
        var files = Directory.Exists(media)
            ? Directory.EnumerateFiles(media, "*.webp", SearchOption.AllDirectories).Where(Helpers.AnimatedWebp.LooksAnimated).Take(many).ToList()
            : [];
        var pictures = Path.Combine(Path.GetTempPath(), "wafluent-wic");
        lines.Add($"{files.Count} animated sticker file(s) under {media}; {depth} frame(s) of each, both decoders, compared pixel by pixel; "
                  + $"pictures of the first frames to {pictures} (old | new | difference x4)");
        foreach (var file in files)
        {
            var compared = await Helpers.AnimatedWebp.CompareDecodersAsync(file, depth, pictures);
            if (compared.Count == 0) lines.Add($"{Path.GetFileName(file)}: not an animation after all");
            else lines.AddRange(compared);
        }
        Save();
    }

    /// <summary>
    /// WAFLUENT_SELFTEST=contacts: exercise the real ChatDto -> MainViewModel.Upsert -> Chat
    /// binding with no core and no WhatsApp mutation. The report goes to
    /// %TEMP%\wafluent-contact-binding.txt and includes PropertyChanged coverage for removal.
    /// </summary>
    internal void ContactBindingReport()
    {
        var lines = new List<string> { "contact binding self-test; no core and no WhatsApp mutation" };
        var failures = 0;
        void Check(bool condition, string name)
        {
            lines.Add($"{(condition ? "PASS" : "FAIL")} {name}");
            if (!condition) failures++;
        }

        var viewModel = new ViewModels.MainViewModel(null);
        const string id = "100000000000999@lid";
        ChatDto Dto(string name, bool saved, string pushName) => new(
            id, name, false, 0, false, false, false, 1,
            new PreviewDto("", "text", false), false, 0, null, null, 0, false, saved, [],
            pushName, new PhoneDto("BR", "+55", "11999990999"));

        var chat = viewModel.Upsert(Dto("Saved", true, "New"));
        Check(chat.Name == "Saved", "saved full name reaches Chat.Name");
        Check(chat.IsSaved, "saved flag reaches Chat.IsSaved");
        Check(chat.PushName == "New", "independent pushname reaches Chat.PushName");
        Check(chat.PushNameLine == "~New", "pushname line is computed beside the saved name");

        var changes = new List<string?>();
        chat.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        var same = viewModel.Upsert(Dto("New", false, "New"));
        Check(ReferenceEquals(chat, same), "removal updates the existing chat object");
        Check(chat.Name == "New", "removal falls back to pushname in Chat.Name");
        Check(!chat.IsSaved, "removal clears Chat.IsSaved");
        Check(chat.PushNameLine == "", "pushname line follows the new display name");
        Check(changes.Contains(nameof(Chat.Name)), "Chat.Name raises PropertyChanged");
        Check(changes.Contains(nameof(Chat.IsSaved)), "Chat.IsSaved raises PropertyChanged");
        Check(changes.Contains(nameof(Chat.PushNameLine)), "Chat.Name also raises PushNameLine");

        lines.Add($"{failures} failure(s)");
        File.WriteAllLines(Path.Combine(Path.GetTempPath(), "wafluent-contact-binding.txt"), lines);
    }

    /// <summary>
    /// WAFLUENT_SELFTEST=mp4: runs the pure synthetic ISO-BMFF/parser/decision fixtures without
    /// a core, a chat, or a WhatsApp mutation. The report goes to %TEMP%\\wafluent-mp4.txt.
    /// </summary>
    internal void Mp4Report()
    {
        var report = Path.Combine(Path.GetTempPath(), "wafluent-mp4.txt");
#if DEBUG
        var result = Mp4InfoTests.Run();
        File.WriteAllText(report, result.Report + Environment.NewLine + $"{result.Failed} failure(s)");
#else
        File.WriteAllText(report, "MP4 fixtures are included in DEBUG builds only.");
#endif
    }

    /// <summary>
    /// WAFLUENT_SELFTEST=channel-previews: runs the real channel subtitle formatter against the
    /// default and pt-BR resources, without a core, a chat, or a WhatsApp mutation.
    /// </summary>
    internal void ChannelPreviewReport()
    {
        var report = Path.Combine(Path.GetTempPath(), "wafluent-channel-previews.txt");
#if DEBUG
        var result = FormatTests.Run();
        File.WriteAllText(report, result.Report + Environment.NewLine + $"{result.Failed} failure(s)");
#else
        File.WriteAllText(report, "Channel preview fixtures are included in DEBUG builds only.");
#endif
    }

    /// <summary>The report for the mode the environment asks for, or nothing.</summary>
    internal void StartScrollReportIfAsked()
    {
        var mode = Environment.GetEnvironmentVariable("WAFLUENT_SELFTEST");
        switch (mode)
        {
            case "scroll-live":
            case "scroll-long":
                Root.Loaded += async (_, _) => await ScrollReportAsync(mode == "scroll-long");
                break;
            case "churn":
                Root.Loaded += async (_, _) => await ChurnAsync();
                break;
            case "retained":
                Root.Loaded += async (_, _) => await RetainedAsync();
                break;
            case "wic":
                Root.Loaded += async (_, _) => await WicReportAsync();
                break;
            case "contacts":
                Root.Loaded += (_, _) => ContactBindingReport();
                break;
            case "mp4":
                Root.Loaded += (_, _) => Mp4Report();
                break;
            case "channel-previews":
                Root.Loaded += (_, _) => ChannelPreviewReport();
                break;
        }
    }
}
