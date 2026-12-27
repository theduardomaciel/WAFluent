using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace WhatsAppNative.Controls;

/// <summary>
/// Message bubble chrome. Colours come from the Incoming/Outgoing visual states in
/// Styles/Theme.xaml so they follow light/dark theme changes. Either bubble style — iMessage
/// (the default, fully round) or WhatsApp's — draws the same little point off the top corner
/// of the first bubble in a run, at the side the bubble hangs from.
/// </summary>
public sealed partial class Bubble : ContentControl
{
    private const double TailWidth = 8;

    /// <summary>WhatsApp's point, off the bubble's top corner (the corner it leaves is square).</summary>
    private const string Point = "M8,0 L1.6,0 C0.3,0 -0.1,1.3 0.7,2.3 L8,13 Z";

    /// <summary>A geometry belongs to one path, so each bubble parses its own.</summary>
    private static Geometry Parse(string data) =>
        (Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(typeof(Geometry), data);

    public static readonly DependencyProperty TailProperty = DependencyProperty.Register(
        nameof(Tail), typeof(bool), typeof(Bubble), new PropertyMetadata(false, (d, _) => ((Bubble)d).UpdateState()));

    /// <summary>First of a run: draws the tail.</summary>
    public bool Tail { get => (bool)GetValue(TailProperty); set => SetValue(TailProperty, value); }

    public Bubble()
    {
        ActualThemeChanged += (_, _) => UpdateState();   // the tail follows the bubble's colour
    }

    public static readonly DependencyProperty IsOutgoingProperty = DependencyProperty.Register(
        nameof(IsOutgoing), typeof(bool), typeof(Bubble),
        new PropertyMetadata(false, (d, _) => ((Bubble)d).UpdateState()));

    public bool IsOutgoing { get => (bool)GetValue(IsOutgoingProperty); set => SetValue(IsOutgoingProperty, value); }

    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(bool), typeof(Bubble), new PropertyMetadata(false, (d, _) => ((Bubble)d).UpdateState()));

    /// <summary>As wide as the space it's given (a channel's post, one column with the others) instead of as wide as its words.</summary>
    public bool Fill { get => (bool)GetValue(FillProperty); set => SetValue(FillProperty, value); }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        UpdateState();
    }

    private void UpdateState()
    {
        HorizontalAlignment = Fill ? HorizontalAlignment.Stretch : IsOutgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        VisualStateManager.GoToState(this, IsOutgoing ? "Outgoing" : "Incoming", false);
        if (GetTemplateChild("Chrome") is not Border chrome || GetTemplateChild("TailShape") is not Microsoft.UI.Xaml.Shapes.Path tail) return;

        var radius = Helpers.Ui.IMessage ? Helpers.Ui.BubbleRadius : 8;

        // The body sits on the same edge as everything else in the conversation (a sticker, a
        // photo): the control itself steps out by the gutter so the body lands flush, and the point
        // fills the gutter beside it. Reserving the room inside the control instead (and leaving
        // the control in place) pushed every bubble 8 px off the edge, which is what read as inset.
        Margin = IsOutgoing ? new Thickness(0, 0, -TailWidth, 0) : new Thickness(-TailWidth, 0, 0, 0);
        chrome.Margin = IsOutgoing ? new Thickness(0, 0, TailWidth, 0) : new Thickness(TailWidth, 0, 0, 0);
        chrome.BorderThickness = Helpers.Ui.IMessage ? new Thickness(0) : new Thickness(0, 0, 0, 1);
        chrome.CornerRadius = !Tail ? new CornerRadius(radius)
                            : IsOutgoing ? new CornerRadius(radius, 0, radius, radius)
                            : new CornerRadius(0, radius, radius, radius);   // the tail's corner is square

        tail.Data ??= Parse(Point);
        tail.Width = TailWidth;
        tail.Height = 13;
        tail.VerticalAlignment = VerticalAlignment.Top;
        tail.Visibility = Tail ? Visibility.Visible : Visibility.Collapsed;
        tail.Fill = chrome.Background;   // set here: a binding misses the state's change on recycled bubbles
        tail.HorizontalAlignment = IsOutgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        tail.RenderTransform = new Microsoft.UI.Xaml.Media.ScaleTransform { ScaleX = IsOutgoing ? -1 : 1, CenterX = tail.Width / 2 };
    }

    /// <summary>Re-reads the look.</summary>
    public void Refresh() => UpdateState();
}
