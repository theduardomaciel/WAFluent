using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace WhatsAppNative.Controls;

/// <summary>
/// Vertical list layout for the conversation that remembers every message's measured height.
///
/// StackLayout guesses the rows it hasn't realized from the average height of those on
/// screen. Chat rows vary wildly (a one-liner, a 360 px photo), so that guess changes as you
/// scroll, the list's total height changes under the ScrollViewer, and near the bottom the two
/// fight: the view flickers and won't settle at the end. Here a row measured once keeps its
/// height, so the total only changes when a never-seen row is measured for the first time.
///
/// Where each row sits is kept as a sum over the rows above it — its height plus the gap above
/// it, its "slot" — in a Fenwick tree: a row's offset is a O(log n) query, a row re-measured to
/// a different height is a O(log n) update, and the rows the window actually falls on are
/// found by binary search. Walking every row of a long chat on every pass cost milliseconds
/// a frame; the tree costs microseconds, and is rebuilt whole only when the rows themselves
/// are inserted, removed or re-read after a change batch.
/// </summary>
public sealed partial class ChatLayout : VirtualizingLayout
{
    private const double FallbackHeight = 64;

    /// <summary>Gap between rows.</summary>
    public double Spacing { get; set; } = 6;

    private readonly List<double> _heights = new();   // NaN: never measured
    private readonly List<double> _gaps = new();      // the room each row leaves under itself, to the one below
    private List<(UIElement Element, double Top, double Height)> _arranged = new();

    /// <summary>The pass being built, and the rows it kept: both reused, so a pass allocates nothing.</summary>
    private List<(UIElement Element, double Top, double Height)> _arranging = new();
    private readonly HashSet<UIElement> _kept = new();

    private double _measuredSum;
    private int _measuredCount;
    private double _estimate = double.NaN;   // the height given to rows never measured, once settled

    /// <summary>The slots' Fenwick tree, one entry per row plus one at the front. Prefix(i) is row i's y.</summary>
    private double[] _bit = new double[65];
    private int _bitN;                          // rows the tree currently holds
    private bool _bitDirty = true;              // the tree no longer matches the heights and gaps
    private bool _gapsDirty = true;             // a change batch may have moved run tails: read the gaps again
    private double _slotEstimate = FallbackHeight;   // the estimate the tree was last built with

    /// <summary>Rows put in above the ones on screen since the last pass, waiting for it to total them.</summary>
    private int _prepended;

    /// <summary>
    /// Set by the window: the conversation grew at the top by this many pixels because rows went
    /// in above the ones on screen, and the view has to move down by as much to stay where it was.
    /// </summary>
    internal Action<double>? Prepended;

    protected override void UninitializeForContextCore(VirtualizingLayoutContext context)
    {
        _heights.Clear();
        _gaps.Clear();
        _arranged.Clear();
        _arranging.Clear();
        _kept.Clear();
        _measuredSum = 0;
        _measuredCount = 0;
        _estimate = double.NaN;
        _slotEstimate = FallbackHeight;
        _bitN = 0;
        _bitDirty = true;
        _gapsDirty = true;
    }

    protected override void OnItemsChangedCore(VirtualizingLayoutContext context, object source, NotifyCollectionChangedEventArgs args)
    {
        // What it is told, in its own words (the self-test reads it).
        Told?.Add(args.Action switch
        {
            NotifyCollectionChangedAction.Add => $"Add of {args.NewItems?.Count ?? 1} at {args.NewStartingIndex}",
            NotifyCollectionChangedAction.Remove => $"Remove of {args.OldItems?.Count ?? 1} at {args.OldStartingIndex}",
            NotifyCollectionChangedAction.Replace => $"Replace at {args.NewStartingIndex}",
            NotifyCollectionChangedAction.Move => $"Move from {args.OldStartingIndex} to {args.NewStartingIndex}",
            _ => "Reset",
        });
        // Every change that moves a row's offset marks the sums stale from that row on; the gaps
        // are re-read as well, because a change batch rewrites run tails (UpdateRuns) without
        // telling the list row by row. The tree is rebuilt at the next pass, not here.
        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Add when args.NewStartingIndex >= 0 && args.NewStartingIndex <= _heights.Count:
                // Rows in front of the ones on screen: the conversation grew at its top, and the
                // view will have to be moved down by that much (see MeasureOverride).
                if (args.NewStartingIndex == 0 && _heights.Count > 0) _prepended += args.NewItems?.Count ?? 1;
                // An array rather than Enumerable.Repeat: InsertRange walks its argument, and a
                // filled array is walked without an iterator object being made for it.
                var added = args.NewItems?.Count ?? 1;
                _heights.InsertRange(args.NewStartingIndex, Fill(new double[added], double.NaN));
                _gaps.InsertRange(args.NewStartingIndex, new double[added]);
                _gapsDirty = true;
                break;
            case NotifyCollectionChangedAction.Remove when args.OldStartingIndex >= 0:
                var removed = Math.Min(args.OldItems?.Count ?? 1, _heights.Count - args.OldStartingIndex);
                for (var i = 0; i < removed; i++) Forget(_heights[args.OldStartingIndex + i]);
                if (removed > 0)
                {
                    _heights.RemoveRange(args.OldStartingIndex, removed);
                    _gaps.RemoveRange(args.OldStartingIndex, removed);
                }
                _gapsDirty = true;
                break;
            case NotifyCollectionChangedAction.Replace:
                // Same row, new content: the old height is a good guess until it's re-measured,
                // but the gaps around it follow the new message's tail.
                _gapsDirty = true;
                break;
            case NotifyCollectionChangedAction.Move when args.OldStartingIndex >= 0 && args.OldStartingIndex < _heights.Count:
                var h = _heights[args.OldStartingIndex];
                var g = _gaps[args.OldStartingIndex];
                _heights.RemoveAt(args.OldStartingIndex);
                _gaps.RemoveAt(args.OldStartingIndex);
                _heights.Insert(Math.Min(args.NewStartingIndex, _heights.Count), h);
                _gaps.Insert(Math.Min(args.NewStartingIndex, _gaps.Count), g);
                _gapsDirty = true;
                break;
            default:   // Reset (another chat, or the list reloaded)
                _prepended = 0;
                _heights.Clear();
                _gaps.Clear();
                _measuredSum = 0;
                _measuredCount = 0;
                _estimate = double.NaN;
                _slotEstimate = FallbackHeight;
                _gapsDirty = true;
                break;
        }
        InvalidateMeasure();
    }

    /// <summary>Set by the self-test: every row that took time to get or measure (kind, ms, ms, when).</summary>
    internal static List<(string Kind, double Get, double Measure, long At)>? Profile;

    /// <summary>Set by the self-test: the moment its stopwatch started, which the rows' times are read against.</summary>
    internal static long ProfileFrom;

    /// <summary>One measure pass, as the self-test reads it.</summary>
    internal struct PassRecord
    {
        public int Rows;           // rows it arranged
        public int Built;          // rows it had to build rather than got handed back
        public double GetMs;       // getting those rows' elements
        public double RowMs;       // measuring those rows
        public double MeasureMs;   // the pass entire
        public double ArrangeMs;   // the arrangement that followed
        public double AllocBytes;  // managed bytes the pass allocated
        public double RectY;       // the realization rect it was asked for
        public double RectH;
        public double ViewportY;   // the part of that rect the eye can see
        public double ViewportH;
        public int Visible;        // rows it arranged inside the viewport
        public int Buffered;       // rows it arranged only in the cache around it
        public int Count;          // rows in the conversation at that point
        public bool Rebuilt;       // the sums were rebuilt in this pass (something changed before it)
        public double CoveredPx;   // how much of the viewport its rows cover
        public double BlankPx;     // what is left of the viewport after them (not at either end)
        public int VisibleBuilt;   // rows it had to build that are on screen already
        public int Fresh;          // of those it built, ones the repeater had no element for
        public int Swapped;        // of those it built, ones whose element showed a different message
        public int Known;          // of those it built, rows whose height was already measured
        public bool Moved;         // rows went in above it: it read the window as moved and asked the view to move
    }

    /// <summary>
    /// Set by the self-test: every pass, with the rows it arranged, how many of those it had to
    /// build (the rest it was handed already built), what getting and measuring those rows cost,
    /// and what the pass itself cost — measure then the arrange that follows it.
    /// </summary>
    internal static List<PassRecord>? Passes;

    /// <summary>Set by the self-test: what part of the conversation the window shows, for the report.</summary>
    internal static (double Top, double Height) Viewport;

    /// <summary>The elements handed out last pass, so a pass can tell a row it built from a row it got back.</summary>
    private readonly HashSet<UIElement> _previous = new();

    /// <summary>Which entry of <see cref="Passes"/> the arrange now running belongs to.</summary>
    private int _passIndex = -1;

    /// <summary>Set by the self-test: every change of the source, as the layout was told of it.</summary>
    internal static List<string>? Told;

    /// <summary>Rows it holds a height for right now (the self-test reads it).</summary>
    internal int KnownRows => _heights.Count;

    /// <summary>Rows whose height was measured for real rather than guessed (the self-test reads it).</summary>
    internal int MeasuredRows => _measuredCount;

    protected override Size MeasureOverride(VirtualizingLayoutContext context, Size availableSize)
    {
        var passBegan = System.Diagnostics.Stopwatch.GetTimestamp();
        var passAllocFrom = Passes is not null ? GC.GetTotalAllocatedBytes() : 0;   // the self-test's allocation probe
        var count = context.ItemCount;
        // A prepend's correction is owed only while the rows it counted are here. The source is
        // swapped for another chat's (ItemsSource is set to null, then to the chat) and the layout
        // is measured with nothing in it before the page lands: what's left of that count would ask
        // for the height of rows the tree holds none of, which is a read past its end.
        if (_prepended > count) _prepended = 0;
        // Events and the source can disagree after a burst of changes; the source wins.
        if (_heights.Count > count)
        {
            _heights.RemoveRange(count, _heights.Count - count);
            _gaps.RemoveRange(count, _gaps.Count - count);
            _bitN = count;   // entries above the end are never read again
        }
        while (_heights.Count < count)
        {
            _heights.Add(double.NaN);
            _gaps.Add(0);
            _gapsDirty = true;
        }

        // The room a row leaves follows its message's tail, and run tails are rewritten silently
        // after every change batch — so after a batch the gaps are read again, once, here.
        if (_gapsDirty) RecomputeGaps(context, count);

        var width = double.IsInfinity(availableSize.Width) ? 600 : availableSize.Width;
        // Rows never measured all take one height, taken from the first row measured and then kept.
        // Averaging again on every pass made the guess follow whatever had just been measured: a
        // chat opened at its end (a photo there, text above) had everything above it stretched by
        // the photos' height, which moved the window onto the text, which pulled the average down,
        // which moved the window back — a pass up and a pass down, for frame after frame.
        if (double.IsNaN(_estimate) && _measuredCount > 0)
        {
            _estimate = _measuredSum / _measuredCount;
            _slotEstimate = _estimate;
            _bitDirty = true;   // every unmeasured row's slot takes the new estimate
        }
        var estimate = double.IsNaN(_estimate) ? FallbackHeight : _estimate;
        var rebuilt = _bitDirty;
        if (rebuilt) RebuildBit(count);
#if DEBUG
        // The cached sums must be the numbers a full walk would produce.
        if (rebuilt || ++_assertEvery % 128 == 0) AssertSums(count);
#endif
        var window = context.RealizationRect;
        var anchor = context.RecommendedAnchorIndex;   // a row asked for by GetOrCreateElement (jump to message)
        // What the eye sees, for the self-test's report: the realization rect is the viewport plus
        // the list's cache around it, and the two are what a pass that builds many rows is asked for.
        var (viewportTop, viewportHeight) = Viewport;
        var visible = 0;
        var buffered = 0;
        var covered = 0.0;
        var visibleBuilt = 0;
        var total = Prefix(count);

        // Rows went in above the ones on screen: everything below them moved down by exactly the
        // room they take, so the window the repeater hands this pass is stale by that much — read
        // as it stands, the pass would find the new page under the view and build every row of it
        // for a frame that is about to be scrolled out of sight. It is read as if the view had
        // already moved instead: the rows found are the ones that were on screen, their elements
        // are still here, nothing is built, and the window is asked to move by the same amount in
        // the same pass (Prepended), so the frame that shows the new offset already has its rows.
        var grew = 0.0;
        var moved = Prepended;
        if (_prepended > 0)
        {
            if (moved is not null) grew = Prefix(_prepended);
            _prepended = 0;
        }
        var windowTop = window.Y + grew;
        var windowBottom = window.Y + window.Height + grew;
        viewportTop += grew;

        var arranging = _arranging;
        arranging.Clear();
        _kept.Clear();
        var replant = false;
        var built = 0;                  // rows this pass had to build rather than got handed back
        var (fresh, swapped, knownBuilt) = (0, 0, 0);  // how many of those were new elements, the wrong message, a row seen before
        double getMs = 0, rowMs = 0;    // what getting and measuring those rows cost (the self-test reads it)

        // Where the window falls in the conversation: two binary searches over the cached sums,
        // instead of a walk over every row reading each one's message.
        var lo = FirstReaching(windowTop, count);    // first row whose bottom edge reaches the window's top
        var hi = FirstBelow(windowBottom, count);  // first row that starts below the window

        void Realize(int i)
        {
            // The row's message, read once a pass: the element it may have been given and the
            // diagnostic below both want it, and each read is a call into the repeater.
            var item = context.GetItemAt(i);
            var y = Prefix(i);
            var before = _heights[i];
            var height = double.IsNaN(before) ? estimate : before;
            var wasBuilt = built;
            var ticking = Passes is not null || Profile is not null;   // the self-test's stopwatches
            var began = ticking ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            var element = context.GetOrCreateElementAt(i);
            var made = ticking ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            // A message replaced in place (a vote, an edit, a finished download) still has
            // the old message's element: the layout, not the repeater, has to swap it.
            // (Message rows carry their message in Tag; the repeater leaves DataContext unset.)
            if (element is FrameworkElement { Tag: Models.Message shown } && !ReferenceEquals(shown, item))
            {
                context.RecycleElement(element);
                element = context.GetOrCreateElementAt(i);
                replant = true;
                built++;
                swapped++;
            }
            else if (!_previous.Contains(element))
            {
                built++;
                fresh++;
            }
            element.Measure(new Size(width, double.PositiveInfinity));
            // What a row costs, by kind (the self-test reads it): getting the element, and measuring it.
            if (ticking)
            {
                var (get, measure) = (System.Diagnostics.Stopwatch.GetElapsedTime(began, made).TotalMilliseconds, System.Diagnostics.Stopwatch.GetElapsedTime(made).TotalMilliseconds);
                getMs += get;
                rowMs += measure;
                if (Profile is { } profile && get + measure > 0.5)
                    profile.Add(((built > wasBuilt ? "+" : "") + ((item as Models.Message)?.Kind.ToString() ?? "?"), get, measure, began));
            }
            height = element.DesiredSize.Height;
            Remember(i, height);
            arranging.Add((element, y, height));
            _kept.Add(element);
            var inView = viewportHeight > 0 && y + height > viewportTop && y < viewportTop + viewportHeight;
            if (inView)
            {
                visible++;
                covered += Math.Min(y + height, viewportTop + viewportHeight) - Math.Max(y, viewportTop);
                if (built > wasBuilt)
                {
                    visibleBuilt++;
                    if (!double.IsNaN(before)) knownBuilt++;
                }
            }
            else buffered++;
            // It came out a different height than the one it was placed at.
            replant |= !double.IsNaN(before) && Math.Abs(before - height) > 0.5;
        }

        for (var i = lo; i < hi && i < count; i++)
        {
            var y = Prefix(i);
            var before = _heights[i];
            var height = double.IsNaN(before) ? estimate : before;
            if ((y + height >= windowTop && y <= windowBottom) || i == anchor) Realize(i);
        }
        // A row asked for by index (jump to message) can sit outside the window.
        if (anchor >= 0 && anchor < count && (anchor < lo || anchor >= hi)) Realize(anchor);

        // Rows that scrolled out of the window (or whose message was removed) go back to the pool.
        foreach (var (element, _, _) in _arranged)
        {
            if (_kept.Contains(element)) continue;
            try
            {
                context.RecycleElement(element);
            }
            catch (Exception)
            {
                // Already released by the repeater.
            }
        }
        // This pass's rows are now the ones to compare against; the list it replaced is emptied
        // at the top of the next pass.
        (_arranged, _arranging) = (arranging, _arranged);
        // The rows are placed where they now are, which is where the view is about to be: move it.
        if (grew > 0) moved!(grew);
        var measureMs = System.Diagnostics.Stopwatch.GetElapsedTime(passBegan).TotalMilliseconds;

        // What this pass cost, and how many rows of it had to be built; the arrange that follows
        // fills in its own half (the self-test reads it).
        if (Passes is { } passes)
        {
            passes.Add(new PassRecord
            {
                Rows = _arranged.Count,
                Built = built,
                GetMs = getMs,
                RowMs = rowMs,
                MeasureMs = measureMs,
                AllocBytes = GC.GetTotalAllocatedBytes() - passAllocFrom,
                RectY = windowTop,
                RectH = windowBottom - windowTop,
                ViewportY = viewportTop,
                ViewportH = viewportHeight,
                Visible = visible,
                Buffered = buffered,
                Count = count,
                Rebuilt = rebuilt,
                CoveredPx = covered,
                BlankPx = viewportHeight > 0 && viewportTop > 1 && viewportTop + viewportHeight < total - 1
                    ? Math.Max(0, viewportHeight - covered) : 0,
                VisibleBuilt = visibleBuilt,
                Moved = grew > 0,
                Fresh = fresh,
                Swapped = swapped,
                Known = knownBuilt,
            });
            _passIndex = passes.Count - 1;
        }
        _previous.Clear();
        foreach (var (element, _, _) in _arranged) _previous.Add(element);

        // A message replaced in place (a vote, a download finishing) gets a fresh element here,
        // and a row that changed height needs placing again; if the list's size didn't change,
        // nothing else would arrange either, and the row would stay unplaced (the old look, or
        // overlapping the one below) until the next scroll. Everything else is already placed
        // where it was, so a pass that changes nothing costs no arrange.
        if (replant && _arranged.Count > 0 && VisualTreeHelper.GetParent(_arranged[0].Item1) is ItemsRepeater repeater)
            repeater.InvalidateArrange();

        Profile?.Add(("#measure pass", measureMs, _arranged.Count, passBegan));
        return new Size(width, Math.Max(0, Prefix(count)));
    }

    protected override Size ArrangeOverride(VirtualizingLayoutContext context, Size finalSize)
    {
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (var (element, top, height) in _arranged)
            element.Arrange(new Rect(0, top, finalSize.Width, height));
        var ms = System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds;
        Profile?.Add(("#arrange pass", ms, _arranged.Count, began));
        if (Passes is { } passes && _passIndex >= 0 && _passIndex < passes.Count)
        {
            var pass = passes[_passIndex];
            pass.ArrangeMs = ms;
            passes[_passIndex] = pass;
        }
        _passIndex = -1;
        return finalSize;
    }

    private static double[] Fill(double[] values, double value)
    {
        Array.Fill(values, value);
        return values;
    }

    /// <summary>
    /// Bubbles in a run sit 2 px apart: the next one continues the run when it has no tail
    /// (a tail, the point off the top corner, starts one).
    /// </summary>
    private double Gap(object current, object next)
    {
        if (current is not Models.Message { Kind: not Models.MessageKind.DateDivider }
            || next is not Models.Message { Kind: not Models.MessageKind.DateDivider } b) return Spacing;
        if (b.IsPost) return Spacing;   // a channel's post is a card of its own: no tail, and the full gap either way
        return !b.HasTail ? 2 : Spacing;
    }

    /// <summary>
    /// Reads every row's message once to fill the gaps — once per change batch, not per pass. A row's
    /// slot in the sums is its height plus the room under it, so that is the shape read here: the
    /// room between this row and the next belongs to this one. Filling the gap *above* each row
    /// instead put each row where the one before it should have started, so every message showed the
    /// gap of the message over it — a run read as if the room for a new speaker came after the first
    /// bubble of the run rather than before it.
    /// </summary>
    private void RecomputeGaps(VirtualizingLayoutContext context, int count)
    {
        object? previous = null;
        for (var i = 0; i < count; i++)
        {
            var item = context.GetItemAt(i);
            if (previous is not null) _gaps[i - 1] = Gap(previous, item);
            previous = item;
        }
        // Every row's slot is filled by the pair it starts, but the last one starts no pair: nothing
        // sits under it. Written once here rather than to every slot inside the loop, where the next
        // pair would overwrite it again.
        if (count > 0) _gaps[count - 1] = 0;
        _gapsDirty = false;
        _bitDirty = true;
    }

    /// <summary>Rebuilds the tree from the heights and gaps as they stand — after rows moved in or out.</summary>
    private void RebuildBit(int count)
    {
        if (_bit.Length < count + 1) Array.Resize(ref _bit, Math.Max(count + 1, _bit.Length * 2));
        Array.Clear(_bit, 0, count + 1);
        for (var i = 1; i <= count; i++)
        {
            var h = double.IsNaN(_heights[i - 1]) ? _slotEstimate : _heights[i - 1];
            _bit[i] = h + _gaps[i - 1];
        }
        for (var i = 1; i <= count; i++)
        {
            var j = i + (i & -i);
            if (j <= count) _bit[j] += _bit[i];
        }
        _bitN = count;
        _bitDirty = false;
    }

    /// <summary>Row i's y: the sum of every slot above it, in O(log n).</summary>
    private double Prefix(int i)
    {
        var s = 0.0;
        // The tree holds slots 1.._bitN and nothing above them: an index past its end is a caller
        // asking about rows it doesn't have, and reading there is what a crash is made of.
        for (var x = Math.Min(i, _bitN); x > 0; x -= x & -x) s += _bit[x];
        return s;
    }

    /// <summary>
    /// How much of the viewport the rows placed leave uncovered, after the fact (the self-test
    /// reads it): the gap between the arranged rows and what the eye is looking at, measured
    /// against the viewport as it stands now rather than the rect the pass was handed.
    /// </summary>
    internal double BlankIn(double top, double height)
    {
        if (height <= 0) return 0;
        var covered = 0.0;
        foreach (var (_, y, h) in _arranged)
        {
            var a = Math.Max(y, top);
            var b = Math.Min(y + h, top + height);
            if (b > a) covered += b - a;
        }
        return Math.Max(0, height - covered);
    }

    /// <summary>Row <paramref name="index"/>'s slot grew by <paramref name="delta"/> — one point update.</summary>
    private void AddToBit(int index, double delta)
    {
        for (var x = index + 1; x <= _bitN; x += x & -x) _bit[x] += delta;
    }

    /// <summary>First row whose bottom edge is at or below <paramref name="y"/>.</summary>
    private int FirstReaching(double y, int count)
    {
        var lo = 0; var hi = count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (Prefix(mid + 1) >= y) hi = mid; else lo = mid + 1;
        }
        return lo;
    }

    /// <summary>First row that starts below <paramref name="y"/>.</summary>
    private int FirstBelow(double y, int count)
    {
        var lo = 0; var hi = count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (Prefix(mid) > y) hi = mid; else lo = mid + 1;
        }
        return lo;
    }

#if DEBUG
    private int _assertEvery;

    /// <summary>The cached sums against a full walk over the rows: they must be the same numbers.</summary>
    private void AssertSums(int count)
    {
        var y = 0.0;
        for (var i = 0; i < count; i++)
        {
            if (i % 97 == 0)
                System.Diagnostics.Debug.Assert(Math.Abs(Prefix(i) - y) < 1e-6, $"prefix[{i}]: cached {Prefix(i)}, walked {y}");
            var h = double.IsNaN(_heights[i]) ? _slotEstimate : _heights[i];
            y += _gaps[i] + h;
        }
        System.Diagnostics.Debug.Assert(Math.Abs(Prefix(count) - y) < 1e-6, $"total: cached {Prefix(count)}, walked {y}");
    }
#endif

    private void Remember(int index, double height)
    {
        var before = _heights[index];
        Forget(before);
        _heights[index] = height;
        _measuredSum += height;
        _measuredCount++;
        // The row's slot in the sums changed with its measured height; everything below shifts by the delta.
        var delta = height - (double.IsNaN(before) ? _slotEstimate : before);
        if (delta != 0) AddToBit(index, delta);
    }

    private void Forget(double height)
    {
        if (double.IsNaN(height)) return;
        _measuredSum -= height;
        _measuredCount--;
    }

}
