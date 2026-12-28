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
/// </summary>
public sealed partial class ChatLayout : VirtualizingLayout
{
    private const double FallbackHeight = 64;

    /// <summary>Gap between rows.</summary>
    public double Spacing { get; set; } = 6;

    private readonly List<double> _heights = new();   // NaN: never measured
    private List<(UIElement Element, double Top, double Height)> _arranged = new();

    /// <summary>The pass being built, and the rows it kept: both reused, so a pass allocates nothing.</summary>
    private List<(UIElement Element, double Top, double Height)> _arranging = new();
    private readonly HashSet<UIElement> _kept = new();

    private double _measuredSum;
    private int _measuredCount;
    private double _estimate = double.NaN;   // the height given to rows never measured, once settled

    protected override void UninitializeForContextCore(VirtualizingLayoutContext context)
    {
        _heights.Clear();
        _arranged.Clear();
        _arranging.Clear();
        _kept.Clear();
        _measuredSum = 0;
        _measuredCount = 0;
        _estimate = double.NaN;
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
        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Add when args.NewStartingIndex >= 0 && args.NewStartingIndex <= _heights.Count:
                _heights.InsertRange(args.NewStartingIndex, Enumerable.Repeat(double.NaN, args.NewItems?.Count ?? 1));
                break;
            case NotifyCollectionChangedAction.Remove when args.OldStartingIndex >= 0:
                var removed = Math.Min(args.OldItems?.Count ?? 1, _heights.Count - args.OldStartingIndex);
                for (var i = 0; i < removed; i++) Forget(_heights[args.OldStartingIndex + i]);
                if (removed > 0) _heights.RemoveRange(args.OldStartingIndex, removed);
                break;
            case NotifyCollectionChangedAction.Replace:
                break;   // same row, new content: the old height is a good guess until it's re-measured
            case NotifyCollectionChangedAction.Move when args.OldStartingIndex >= 0 && args.OldStartingIndex < _heights.Count:
                var h = _heights[args.OldStartingIndex];
                _heights.RemoveAt(args.OldStartingIndex);
                _heights.Insert(Math.Min(args.NewStartingIndex, _heights.Count), h);
                break;
            default:   // Reset (another chat, or the list reloaded)
                _heights.Clear();
                _measuredSum = 0;
                _measuredCount = 0;
                _estimate = double.NaN;
                break;
        }
        InvalidateMeasure();
    }

    /// <summary>Set by the self-test: every row that took time to get or measure (kind, ms, ms).</summary>
    internal static List<(string Kind, double Get, double Measure)>? Profile;

    /// <summary>
    /// Set by the self-test: every pass, with the rows it arranged, how many of those it had to
    /// build (the rest it was handed already built), what getting and measuring those rows cost,
    /// and what the pass itself cost — measure then the arrange that follows it.
    /// </summary>
    internal static List<(int Rows, int Built, double GetMs, double RowMs, double MeasureMs, double ArrangeMs)>? Passes;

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
        var count = context.ItemCount;
        // Events and the source can disagree after a burst of changes; the source wins.
        if (_heights.Count > count) _heights.RemoveRange(count, _heights.Count - count);
        while (_heights.Count < count) _heights.Add(double.NaN);

        var width = double.IsInfinity(availableSize.Width) ? 600 : availableSize.Width;
        // Rows never measured all take one height, taken from the first row measured and then kept.
        // Averaging again on every pass made the guess follow whatever had just been measured: a
        // chat opened at its end (a photo there, text above) had everything above it stretched by
        // the photos' height, which moved the window onto the text, which pulled the average down,
        // which moved the window back — a pass up and a pass down, for frame after frame.
        if (double.IsNaN(_estimate) && _measuredCount > 0) _estimate = _measuredSum / _measuredCount;
        var estimate = double.IsNaN(_estimate) ? FallbackHeight : _estimate;
        var window = context.RealizationRect;
        var anchor = context.RecommendedAnchorIndex;   // a row asked for by GetOrCreateElement (jump to message)

        var arranging = _arranging;
        arranging.Clear();
        _kept.Clear();
        var y = 0.0;
        object? above = null;
        var replant = false;
        var built = 0;                  // rows this pass had to build rather than got handed back
        double getMs = 0, rowMs = 0;    // what getting and measuring those rows cost (the self-test reads it)
        for (var i = 0; i < count; i++)
        {
            // The row's message, read once a pass: the gap above it, the element it may have been
            // given, and the diagnostic below all want it, and each read is a call into the
            // repeater. Two a row is a thousand of them twice over on a long chat, every frame.
            var item = context.GetItemAt(i);
            if (above is not null) y += Gap(above, item);
            above = item;

            var before = _heights[i];
            var height = double.IsNaN(before) ? estimate : before;
            if ((y + height >= window.Y && y <= window.Y + window.Height) || i == anchor)
            {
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
                }
                else if (!_previous.Contains(element)) built++;
                element.Measure(new Size(width, double.PositiveInfinity));
                // What a row costs, by kind (the self-test reads it): getting the element, and measuring it.
                if (ticking)
                {
                    var (get, measure) = (System.Diagnostics.Stopwatch.GetElapsedTime(began, made).TotalMilliseconds, System.Diagnostics.Stopwatch.GetElapsedTime(made).TotalMilliseconds);
                    getMs += get;
                    rowMs += measure;
                    if (Profile is { } profile && get + measure > 0.5)
                        profile.Add(((item as Models.Message)?.Kind.ToString() ?? "?", get, measure));
                }
                height = element.DesiredSize.Height;
                Remember(i, height);
                arranging.Add((element, y, height));
                _kept.Add(element);
                // It came out a different height than the one it was placed at.
                replant |= !double.IsNaN(before) && Math.Abs(before - height) > 0.5;
            }
            y += height;
        }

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
        var measureMs = System.Diagnostics.Stopwatch.GetElapsedTime(passBegan).TotalMilliseconds;

        // What this pass cost, and how many rows of it had to be built; the arrange that follows
        // fills in its own half (the self-test reads it).
        if (Passes is { } passes)
        {
            passes.Add((_arranged.Count, built, getMs, rowMs, measureMs, 0));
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

        Profile?.Add(("#measure pass", measureMs, _arranged.Count));
        return new Size(width, Math.Max(0, y));
    }

    protected override Size ArrangeOverride(VirtualizingLayoutContext context, Size finalSize)
    {
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (var (element, top, height) in _arranged)
            element.Arrange(new Rect(0, top, finalSize.Width, height));
        var ms = System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds;
        Profile?.Add(("#arrange pass", ms, _arranged.Count));
        if (Passes is { } passes && _passIndex >= 0 && _passIndex < passes.Count)
        {
            var pass = passes[_passIndex];
            passes[_passIndex] = (pass.Rows, pass.Built, pass.GetMs, pass.RowMs, pass.MeasureMs, ms);
        }
        _passIndex = -1;
        return finalSize;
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

    private void Remember(int index, double height)
    {
        Forget(_heights[index]);
        _heights[index] = height;
        _measuredSum += height;
        _measuredCount++;
    }

    private void Forget(double height)
    {
        if (double.IsNaN(height)) return;
        _measuredSum -= height;
        _measuredCount--;
    }

}
