using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.System;
using WhatsAppNative.Helpers;
using WhatsAppNative.Models;

namespace WhatsAppNative;

/// <summary>
/// Full-window photo viewer. Opens like macOS Quick Look: the picture springs out of its
/// chat bubble to full size while the background dims, and flies back in on close.
/// Zoom: the wheel around the pointer, a pinch, a double-click, Ctrl+/Ctrl-; drag to pan once
/// zoomed — though a sticker is shown as it arrives and is not zoomed at all; right-click for
/// zoom/copy/save/open; ←/→ step through the chat's pictures; Esc or a click outside closes.
/// </summary>
public sealed partial class MainWindow
{
    private List<Message> _viewerItems = [];
    private int _viewerIndex;
    private Message? _viewerOpenedFrom;        // the message whose bubble the viewer grew out of
    private FrameworkElement? _viewerSource;   // that bubble's picture element
    private BitmapImage? _viewerBitmap;        // the still the viewer is showing — what flies
    private int _viewerFlight;                 // the opening or closing under way; older ones ignore themselves
    private bool _viewerClosing;
    private bool _viewerPanning;               // a drag is moving a zoomed picture
    private Point _viewerPanFrom;              // where the drag began,
    private double _viewerPanX, _viewerPanY;   // and the offsets it began at
    private bool _viewerPanned;                // this gesture moved the picture, so it is not a click
    private EventHandler<object>? _viewerZoomStep;   // a zoom gliding into place: one step per frame
    private double? _viewerZoomTo;                   // ...and the zoom it is on its way to
    private bool _viewerFlying;                // the opening flight is up, and a zoom belongs to it
    private Visual? _viewerFlightVisual;       // the picture in flight, the window it shows through,
    private CompositionRoundedRectangleGeometry? _viewerFlightClip;
    private Rect _viewerFlightFull;            // and the rect it has in the viewer before any zoom
    private int _viewerSpring;                 // which run of the flight's spring is the current one

    // ───────────── Open / close ─────────────

    private void Media_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (ViewModel.IsSelecting) return;   // in select mode a tap picks the message instead
        if (sender is not FrameworkElement { Tag: Message message } element) return;
        if (message.MediaPath is { } path && File.Exists(path))
        {
            e.Handled = true;
            OpenViewer(message, element);
            return;
        }
        if (message.Kind == MessageKind.Sticker && message.MediaFailed)
        {
            e.Handled = true;
            ViewModel.RetryDownload(message);
        }
    }

    private static bool IsUnsupportedLottie(Message message) =>
        message.IsLottieSticker || message.MediaPath?.EndsWith(".tgs", StringComparison.OrdinalIgnoreCase) == true;

    private void OpenViewer(Message message, FrameworkElement source)
    {
        // Every entry point comes here, including the message menu and album/gallery tiles.
        // The extension also catches a sent or forwarded row whose optional metadata was lost.
        if (IsUnsupportedLottie(message))
        {
            ShowToast(false, Helpers.Loc.T("text.lottieStickerNotSupported"));
            return;
        }
        // Photos: every downloaded photo in this chat, in order, so ←/→ can walk through them.
        // A sticker opens on its own (no arrows); stickers never show up while stepping photos.
        _viewerItems = message.Kind == MessageKind.Sticker ? [message] : (ViewModel.SelectedChat is { } open ? ViewModels.MainViewModel.Everything(open) : [])
            .Where(m => m.Kind == MessageKind.Image && m.MediaPath is { } p && File.Exists(p))
            .ToList() ?? [];
        if (!_viewerItems.Contains(message)) _viewerItems = [message];
        _viewerIndex = _viewerItems.IndexOf(message);
        _viewerOpenedFrom = message;
        _viewerSource = source;
        _viewerClosing = false;
        _viewerFlight++;

        EnsureViewerSetup();
        Lightbox.Visibility = Visibility.Visible;
        LightboxImage.Opacity = 0;   // the flying copy stands in until it lands
        ShowViewerItem(animateFrom: source);
        SetChrome(visible: true);
        LightboxScroller.Focus(FocusState.Programmatic);
    }

    private void CloseViewer()
    {
        if (Lightbox.Visibility != Visibility.Visible || _viewerClosing) return;
        _viewerClosing = true;
        _viewerFlight++;
        _viewerFlying = false;   // the flight home is the one to follow from here
        SetChrome(visible: false);

        // An animated sticker's frames are not what flies back: take them off here, while the
        // picture is still the one that grew out of the bubble, so it can go home the same way.
        Helpers.AnimatedWebp.Detach(LightboxImage);

        var current = _viewerItems.Count > 0 ? _viewerItems[_viewerIndex] : null;
        // A zoomed picture goes home too: the flight starts from what is on screen — the zoom, the
        // place and the window the viewer has — so it unzooms into the bubble as one movement. Only
        // a bubble that has scrolled away leaves nothing to fly into.
        var canFlyBack = current == _viewerOpenedFrom && _viewerSource is { IsLoaded: true }
                         && IsOnScreen(_viewerSource);
        if (canFlyBack) FlyBack(_viewerSource!);
        else FadeAway();
    }

    private void FinishClose()
    {
        Lightbox.Visibility = Visibility.Collapsed;
        FlyImage.Visibility = Visibility.Collapsed;
        Helpers.AnimatedWebp.Detach(LightboxImage);   // an animated sticker stops with the viewer
        LightboxImage.Source = null;   // release the full-size bitmap
        FlyImage.Source = null;
        if (_viewerSource is not null) _viewerSource.Opacity = 1;
        // A finished animation is still bound to its property and goes on masking whatever is set
        // on it afterwards — an off-centre scale from a fade, say, that every later picture would
        // be shown at. Both are stopped here, and the base values put back.
        var visual = ElementCompositionPreview.GetElementVisual(LightboxImage);
        visual.StopAnimation("Scale");
        visual.StopAnimation("Opacity");
        visual.Scale = Vector3.One;
        LightboxImage.Opacity = 0;   // the next open starts with the flying copy alone
        var fly = ElementCompositionPreview.GetElementVisual(FlyImage);
        fly.StopAnimation("Scale");
        fly.StopAnimation("Translation");
        _viewerBitmap = null;
        _viewerSource = null;
        _viewerPanning = false;
        _viewerPanned = false;
        _viewerFlying = false;
        _viewerFlightVisual = null;
        _viewerFlightClip = null;
        StopGlide();
        _viewerClosing = false;
    }

    /// <summary>Scrim, arrows and caption fade together (their OpacityTransitions).</summary>
    private void SetChrome(bool visible)
    {
        var o = visible ? 1 : 0;
        LightboxScrim.Opacity = o;
        LightboxCaption.Opacity = o;
        LightboxPrev.Opacity = o;
        LightboxNext.Opacity = o;
    }

    // ───────────── Showing a picture ─────────────

    private void ShowViewerItem(FrameworkElement? animateFrom = null)
    {
        var m = _viewerItems[_viewerIndex];

        // Full resolution here (bubbles decode small copies) so zooming stays sharp.
        AnimatedWebp.Detach(LightboxImage);   // the last sticker's frames stop when the viewer moves on
        var bitmap = new BitmapImage();
        _viewerBitmap = bitmap;
        LightboxImage.Source = bitmap;
        StopGlide();
        _viewerFlying = false;   // whatever was in the air is not this picture
        // Back to its own size first: with zooming off below, the factor could not be put back.
        LightboxScroller.ChangeView(0, 0, 1, disableAnimation: true);   // every picture opens at its own size
        // A sticker is shown as it arrives, small and moving: nothing here zooms it (its frames are
        // drawn by Helpers/AnimatedWebp, and a zoom would stretch the canvas they land on).
        LightboxScroller.ZoomMode = m.Kind == MessageKind.Sticker ? ZoomMode.Disabled : ZoomMode.Enabled;
        _viewerPanning = false;
        _viewerPanned = false;

        LightboxCaption.Text = m.Kind == MessageKind.Image ? m.Text : "";
        LightboxCaption.Visibility = LightboxCaption.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        LightboxPrev.Visibility = _viewerIndex > 0 ? Visibility.Visible : Visibility.Collapsed;
        LightboxNext.Visibility = _viewerIndex < _viewerItems.Count - 1 ? Visibility.Visible : Visibility.Collapsed;
        FitViewerImage();

        bitmap.ImageFailed += (_, _) =>
        {
            // A late failure from a picture the viewer has already left must not close this one.
            if (_viewerClosing || !ReferenceEquals(LightboxImage.Source, bitmap)) return;
            ShowToast(false, Helpers.Loc.T(IsUnsupportedLottie(m)
                ? "text.lottieStickerNotSupported"
                : "text.couldntDisplayMedia"));
            // A bitmap that never decoded has no honest flight home; fade out and restore its bubble.
            _viewerOpenedFrom = null;
            CloseViewer();
        };
        if (animateFrom is not null)
        {
            // Fly once the picture's final size is known.
            void Opened(object s, RoutedEventArgs e)
            {
                bitmap.ImageOpened -= Opened;
                if (_viewerClosing || !ReferenceEquals(LightboxImage.Source, bitmap)) return;
                FlyIn(animateFrom, bitmap);
            }
            bitmap.ImageOpened += Opened;
        }
        else
        {
            Land();
            PlayStickerFrames(m, bitmap);
        }
        bitmap.UriSource = new Uri(m.MediaPath!);
    }

    /// <summary>The still takes over from the flying copy: opaque, in its own place.</summary>
    private void Land() => LightboxImage.Opacity = 1;

    /// <summary>
    /// An animated sticker plays here too, but only once its still is where it belongs: the frames
    /// take the Image's source over, and the still is what flies and what flies back, so attaching
    /// them mid-flight would leave the picture that grew out of the bubble behind.
    /// </summary>
    private void PlayStickerFrames(Message m, BitmapImage bitmap)
    {
        // The viewer may have moved on (another picture, or closed) since the flight began.
        if (_viewerClosing || m.Kind != MessageKind.Sticker || m.MediaPath is not { } path) return;
        if (!ReferenceEquals(LightboxImage.Source, bitmap)) return;
        _ = AnimatedWebp.AttachAsync(LightboxImage, path);
    }

    /// <summary>
    /// At zoom 1 the picture fits in the middle with room around it (like WhatsApp: at most
    /// 75% of the height, well clear of the arrows); zooming scales it past that.
    /// </summary>
    private void FitViewerImage()
    {
        LightboxImage.MaxWidth = Math.Max(0, LightboxScroller.ViewportWidth - 280);
        LightboxImage.MaxHeight = Math.Max(0, LightboxScroller.ViewportHeight * 0.75);
    }

    // ───────────── The Quick Look flight ─────────────

    // The picture is never stretched. A bubble shows it cropped to fill its box (stickers: whole),
    // so the flight scales the full picture *uniformly* and animates a rounded crop window
    // between "exactly what the bubble shows" and "the whole picture". First and last frames
    // then match the thumbnail and the viewer pixel for pixel — no snap at either end.

    private const float BubbleCornerRadius = 6f;   // the bubble picture's Border.CornerRadius

    /// <summary>Scale/position of the full picture plus the part of it that shows (in its own coordinates).</summary>
    private readonly record struct Pose(float Scale, Vector3 Translation, Vector2 ClipOffset, Vector2 ClipSize, float Radius);

    /// <summary>
    /// How the full picture (laid out at <paramref name="full"/>) looks as its bubble. The corners
    /// are the bubble's own where it has some (a group's cell, a video's): they are given in the
    /// picture's coordinates, so they shrink with it.
    /// </summary>
    private static Pose BubblePose(Rect bubble, Rect full, bool cropped, double corner = BubbleCornerRadius)
    {
        var fill = Math.Max(bubble.Width / full.Width, bubble.Height / full.Height);   // UniformToFill
        var fit = Math.Min(bubble.Width / full.Width, bubble.Height / full.Height);    // Uniform
        var s = cropped ? fill : fit;
        var clip = cropped ? new Vector2((float)(bubble.Width / s), (float)(bubble.Height / s))
                           : new Vector2((float)full.Width, (float)full.Height);
        var offset = new Vector2(((float)full.Width - clip.X) / 2, ((float)full.Height - clip.Y) / 2);   // centred crop
        return new((float)s, Offset(bubble, full), offset, clip, cropped ? (float)(corner / s) : 0);
    }

    private static Pose FullPose(Rect full) =>
        new(1, Vector3.Zero, Vector2.Zero, new((float)full.Width, (float)full.Height), CornerRadius);

    /// <summary>
    /// What the flight has to become for what the viewer is showing. FlyImage is laid out at the rect
    /// the picture has in the viewer before any zoom — the same picture at the same size — so the
    /// flight needs only the viewer's zoom, the place the viewer draws the picture at (centred while
    /// it still fits, moved by the view's offsets once it doesn't) and the window it shows it
    /// through. With no zoom this is <see cref="FullPose"/> exactly, which is where every flight
    /// used to end.
    /// </summary>
    private Pose ViewerPose(Rect full, double zoom, double offsetX, double offsetY)
    {
        zoom = Math.Max(1, zoom);
        var viewportWidth = LightboxScroller.ViewportWidth;
        var viewportHeight = LightboxScroller.ViewportHeight;
        var width = full.Width * zoom;
        var height = full.Height * zoom;
        // Where the picture's own top-left corner sits on screen, the way the viewer draws it.
        var left = width <= viewportWidth ? (viewportWidth - width) / 2 : -offsetX;
        var top = height <= viewportHeight ? (viewportHeight - height) / 2 : -offsetY;
        // The viewer's window brought back through the zoom: all of the picture while it fits.
        var clipLeft = Math.Clamp(-left / zoom, 0, full.Width);
        var clipTop = Math.Clamp(-top / zoom, 0, full.Height);
        var clipRight = Math.Clamp((viewportWidth - left) / zoom, 0, full.Width);
        var clipBottom = Math.Clamp((viewportHeight - top) / zoom, 0, full.Height);
        var whole = clipRight - clipLeft >= full.Width - 0.5 && clipBottom - clipTop >= full.Height - 0.5;
        return new Pose(
            (float)zoom,
            // The scale is about the picture's centre, so the translation is where the viewer puts the
            // picture, less where it sits at its own size, less what the scale alone does to it.
            new Vector3((float)(left - full.X + (zoom - 1) * full.Width / 2),
                        (float)(top - full.Y + (zoom - 1) * full.Height / 2), 0),
            new Vector2((float)clipLeft, (float)clipTop),
            new Vector2((float)(clipRight - clipLeft), (float)(clipBottom - clipTop)),
            // A window that is the whole picture keeps the rounded corners; one that crops it is the
            // viewer's edge, which has none.
            whole ? CornerRadius : 0f);
    }

    /// <summary>Springs the picture out of its bubble into the viewer.</summary>
    private void FlyIn(FrameworkElement from, BitmapImage bitmap)
    {
        Lightbox.UpdateLayout();
        var full = BoundsIn(LightboxImage, Lightbox);
        var bubble = BoundsIn(from, Lightbox);
        if (full.Width < 1 || bubble.Width < 1 || _viewerClosing)
        {
            Land();
            return;
        }

        var cropped = _viewerItems[_viewerIndex].Kind == MessageKind.Image;
        var (visual, clip) = StartFlight(bitmap, full, BubblePose(bubble, full, cropped));
        from.Opacity = 0;   // the picture has "left" its bubble
        _viewerFlying = true;
        _viewerFlightVisual = visual;
        _viewerFlightClip = clip;
        _viewerFlightFull = full;   // the rect the picture has in the viewer before any zoom
        FlyOut();
    }

    /// <summary>
    /// Sends the picture from where it is to what the viewer is showing: its own size and place when
    /// nothing has been zoomed, and the zoom, the place and the window it has once the wheel, a
    /// double-click or a drag has moved it. Starting the spring again while the picture is in the
    /// air is how a zoom during the expansion is followed rather than waited out — a spring begins
    /// from the value it is already at, so the expansion and the zoom read as one movement.
    /// </summary>
    private void FlyOut() => FlyOut(ViewerPose(_viewerFlightFull, LightboxScroller.ZoomFactor,
        LightboxScroller.HorizontalOffset, LightboxScroller.VerticalOffset));

    private void FlyOut(Pose pose, TimeSpan? beat = null)
    {
        if (_viewerFlightVisual is not { } visual || _viewerFlightClip is not { } clip) return;
        if (beat <= TimeSpan.Zero)
        {
            // Motion off: the picture is put where it was asked to be and the flight is over, which
            // is also what ends a flight an instant zoom interrupts.
            _viewerSpring++;   // any run still in the air is not the one that lands
            SetPose(visual, clip, pose);
            Arrive();
            return;
        }
        var spring = ++_viewerSpring;
        var flight = _viewerFlight;
        var batch = visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        if (beat is { } duration) AnimateTo(visual, clip, pose, duration);
        else AnimateTo(visual, clip, pose, spring: true);
        batch.End();
        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            // A zoom that came after this run began has restarted the spring, and the last run is
            // the one that lands: arriving here would hand over part-way through the zoom.
            if (spring != _viewerSpring || flight != _viewerFlight || _viewerClosing) return;
            Arrive();
        });
    }

    /// <summary>
    /// A zoom just given to the viewer, which the picture in the air follows. The numbers come from
    /// the call rather than from the viewer: ChangeView puts them in force at the next layout, and a
    /// flight sent to where the viewer still is would land a step behind the picture on show.
    /// </summary>
    private void RetargetFlight(double zoom, double offsetX, double offsetY, TimeSpan beat)
    {
        if (!_viewerFlying || _viewerClosing) return;
        FlyOut(ViewerPose(_viewerFlightFull, zoom, offsetX, offsetY), beat);
    }

    /// <summary>
    /// The picture has got where the viewer is showing it: the picture in the viewer takes over, on
    /// the frame the flight stopped at — the same zoom, the same place, the same window.
    /// </summary>
    private void Arrive()
    {
        _viewerFlying = false;
        _viewerZoomTo = null;   // the viewer is at the zoom the flight reached, so nothing is on its way
        _viewerFlightVisual = null;
        _viewerFlightClip = null;
        Land();                                 // hand over to the zoomable picture
        FlyImage.Visibility = Visibility.Collapsed;
        // The bubble stays empty while its picture is out; FinishClose puts it back.
        // A sticker's frames take over only now, with its still where the flight landed.
        if (_viewerBitmap is { } bitmap && _viewerItems.Count > 0) PlayStickerFrames(_viewerItems[_viewerIndex], bitmap);
    }

    /// <summary>The reverse: the picture shrinks back into its bubble, cropping as it goes.</summary>
    private void FlyBack(FrameworkElement to)
    {
        // Not measured through the viewer: a zoomed one would answer with the zoom and the offsets
        // baked into the rect, and this rect is where the picture sits with no zoom on it at all.
        var full = Unzoomed();
        var bubble = BoundsIn(to, Lightbox);
        // The still, not whatever the Image shows: a sticker's frames are a bitmap of their own.
        if (full.Width < 1 || _viewerBitmap is not { } bitmap)
        {
            FadeAway();
            return;
        }

        var cropped = _viewerItems[_viewerIndex].Kind == MessageKind.Image;
        var (visual, clip) = StartFlight(bitmap, full,
            ViewerPose(full, LightboxScroller.ZoomFactor, LightboxScroller.HorizontalOffset, LightboxScroller.VerticalOffset));
        LightboxImage.Opacity = 0;
        to.Opacity = 0;

        var flight = _viewerFlight;
        var batch = visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        AnimateTo(visual, clip, BubblePose(bubble, full, cropped), spring: false);
        batch.End();
        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (flight != _viewerFlight) return;
            FinishClose();
        });
    }

    /// <summary>
    /// Trims the flight to the viewer's row of the window. Its window grows out of the whole picture
    /// as the picture grows, so for a few frames it covers more than the viewer does, and nothing was
    /// cutting it off — a fast zoom during the flight painted over the title bar. The flight never
    /// travels outside the lightbox, which is the row under the title bar.
    /// </summary>
    private void ClipFlightCanvas()
    {
        var clip = ClipOf(ElementCompositionPreview.GetElementVisual(FlyCanvas));
        clip.Offset = Vector2.Zero;
        clip.Size = new Vector2((float)FlyCanvas.ActualWidth, (float)FlyCanvas.ActualHeight);
        clip.CornerRadius = Vector2.Zero;
    }

    /// <summary>
    /// The rect the picture has in the viewer with no zoom on it — where the flight lays its copy
    /// out. Worked out from the picture's own size and the viewer's, since the picture is centred in
    /// the viewer while it fits, and measured from the tree it would come back with the zoom and the
    /// offsets of the moment in it.
    /// </summary>
    private Rect Unzoomed()
    {
        var width = LightboxImage.ActualWidth;
        var height = LightboxImage.ActualHeight;
        return new Rect((LightboxScroller.ViewportWidth - width) / 2, (LightboxScroller.ViewportHeight - height) / 2,
            width, height);
    }

    /// <summary>Shows FlyImage at the full picture's layout rect, set to <paramref name="pose"/>.</summary>
    private (Visual Visual, CompositionRoundedRectangleGeometry Clip) StartFlight(BitmapImage bitmap, Rect full, Pose pose)
    {
        ClipFlightCanvas();   // the viewer is on show here, so the canvas has a size to be trimmed to
        FlyImage.Source = bitmap;
        FlyImage.Width = full.Width;
        FlyImage.Height = full.Height;
        Canvas.SetLeft(FlyImage, full.X);
        Canvas.SetTop(FlyImage, full.Y);
        FlyImage.Visibility = Visibility.Visible;
        FlyImage.Opacity = 1;
        // The copy is laid out at this picture's size before the pose below is set: a Canvas keeps
        // its child's last measured size until the next pass, and one flight's box outliving it
        // drew the expanded picture at the *previous* picture's size, above the viewer, from the
        // first frame of the animation on.
        FlyImage.UpdateLayout();

        var visual = ElementCompositionPreview.GetElementVisual(FlyImage);
        // A flight that has finished stays bound to the property it moved and keeps returning its
        // own last value, so the next spring would start where the last one ended — at the
        // viewer's size and place, showing the expanded picture before the animation began. The
        // old flights are taken off first, and then the pose this one starts from is put in.
        visual.StopAnimation("Scale");
        visual.StopAnimation("Translation");
        visual.CenterPoint = new Vector3((float)full.Width / 2, (float)full.Height / 2, 0);

        var clip = visual.Compositor.CreateRoundedRectangleGeometry();
        visual.Clip = visual.Compositor.CreateGeometricClip(clip);

        visual.Scale = new Vector3(pose.Scale, pose.Scale, 1);
        visual.Properties.InsertVector3("Translation", pose.Translation);
        clip.Offset = pose.ClipOffset;
        clip.Size = pose.ClipSize;
        clip.CornerRadius = new Vector2(pose.Radius);
        return (visual, clip);
    }

    /// <summary>
    /// The same movement as the flight's, on a beat of its own: what a zoom or a drag given mid-flight
    /// is answered with. A spring is the right answer to one journey, but re-started under a moving
    /// pointer or a run of notches it begins from rest every time and trails the hand that moves it.
    /// </summary>
    private static void AnimateTo(Visual visual, CompositionRoundedRectangleGeometry clip, Pose pose, TimeSpan duration)
    {
        var c = visual.Compositor;
        var ease = CloseEasing(c);
        visual.StartAnimation("Scale", Ease(c, new Vector3(pose.Scale, pose.Scale, 1), duration, ease));
        visual.StartAnimation("Translation", Ease(c, pose.Translation, duration, ease));
        clip.StartAnimation("Offset", Ease(c, pose.ClipOffset, duration, ease));
        clip.StartAnimation("Size", Ease(c, pose.ClipSize, duration, ease));
        clip.StartAnimation("CornerRadius", Ease(c, new Vector2(pose.Radius), duration, ease));
    }

    /// <summary>Scale, position, crop window and corner radius all move together, on one curve.</summary>
    private static void AnimateTo(Visual visual, CompositionRoundedRectangleGeometry clip, Pose pose, bool spring)
    {
        var c = visual.Compositor;
        visual.StartAnimation("Scale", spring ? Spring(c, new Vector3(pose.Scale, pose.Scale, 1)) : Ease(c, new Vector3(pose.Scale, pose.Scale, 1)));
        visual.StartAnimation("Translation", spring ? Spring(c, pose.Translation) : Ease(c, pose.Translation));
        clip.StartAnimation("Offset", spring ? Spring(c, pose.ClipOffset) : Ease(c, pose.ClipOffset));
        clip.StartAnimation("Size", spring ? Spring(c, pose.ClipSize) : Ease(c, pose.ClipSize));
        clip.StartAnimation("CornerRadius", spring ? Spring(c, new Vector2(pose.Radius)) : Ease(c, new Vector2(pose.Radius)));
    }

    /// <summary>When there's no bubble to return to: shrink slightly and fade.</summary>
    private void FadeAway()
    {
        var visual = ElementCompositionPreview.GetElementVisual(LightboxImage);
        var compositor = visual.Compositor;
        visual.CenterPoint = new Vector3((float)LightboxImage.ActualWidth / 2, (float)LightboxImage.ActualHeight / 2, 0);

        var scale = compositor.CreateVector3KeyFrameAnimation();
        scale.InsertKeyFrame(1f, new Vector3(0.92f, 0.92f, 1));
        scale.Duration = TimeSpan.FromMilliseconds(180);
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1f, 0f);
        fade.Duration = TimeSpan.FromMilliseconds(180);

        var flight = _viewerFlight;
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        visual.StartAnimation("Scale", scale);
        visual.StartAnimation("Opacity", fade);
        batch.End();
        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (flight != _viewerFlight) return;
            FinishClose();
        });
    }

    private const float CornerRadius = 12f;   // about what Quick Look uses

    /// <summary>
    /// Rounded-rectangle clip on the element's composition visual. It lives in the element's own
    /// coordinates, so the flight's Scale and the viewer's zoom scale the corners along with it.
    /// </summary>
    private static void RoundCorners(UIElement element, double width, double height)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        if (visual.Clip is CompositionGeometricClip { Geometry: CompositionRoundedRectangleGeometry existing })
        {
            existing.Size = new Vector2((float)width, (float)height);
            return;
        }
        var geometry = compositor.CreateRoundedRectangleGeometry();
        geometry.CornerRadius = new Vector2(CornerRadius);
        geometry.Size = new Vector2((float)width, (float)height);
        visual.Clip = compositor.CreateGeometricClip(geometry);
    }

    // Opening springs (slightly bouncy, quick — close to Quick Look); closing eases out.
    // Every property of a flight uses the same curve so they stay in lockstep.
    private const float SpringDamping = 0.72f;
    private static readonly TimeSpan SpringPeriod = TimeSpan.FromMilliseconds(48);
    private static readonly TimeSpan CloseDuration = TimeSpan.FromMilliseconds(260);

    private static SpringVector3NaturalMotionAnimation Spring(Compositor c, Vector3 to)
    {
        var spring = c.CreateSpringVector3Animation();
        spring.FinalValue = to;
        spring.DampingRatio = SpringDamping;
        spring.Period = SpringPeriod;
        return spring;
    }

    private static SpringVector2NaturalMotionAnimation Spring(Compositor c, Vector2 to)
    {
        var spring = c.CreateSpringVector2Animation();
        spring.FinalValue = to;
        spring.DampingRatio = SpringDamping;
        spring.Period = SpringPeriod;
        return spring;
    }

    private static Vector3KeyFrameAnimation Ease(Compositor c, Vector3 to) => Ease(c, to, CloseDuration, CloseEasing(c));

    private static Vector3KeyFrameAnimation Ease(Compositor c, Vector3 to, TimeSpan duration, CompositionEasingFunction ease)
    {
        var a = c.CreateVector3KeyFrameAnimation();
        a.InsertKeyFrame(1f, to, ease);
        a.Duration = duration;
        return a;
    }

    private static Vector2KeyFrameAnimation Ease(Compositor c, Vector2 to) => Ease(c, to, CloseDuration, CloseEasing(c));

    private static Vector2KeyFrameAnimation Ease(Compositor c, Vector2 to, TimeSpan duration, CompositionEasingFunction ease)
    {
        var a = c.CreateVector2KeyFrameAnimation();
        a.InsertKeyFrame(1f, to, ease);
        a.Duration = duration;
        return a;
    }

    private static CompositionEasingFunction CloseEasing(Compositor c) =>
        c.CreateCubicBezierEasingFunction(new Vector2(0.3f, 0f), new Vector2(0.2f, 1f));

    /// <summary>Translation moving the centre of <paramref name="at"/> onto the centre of <paramref name="from"/>.</summary>
    private static Vector3 Offset(Rect from, Rect at) => new(
        (float)(from.X + from.Width / 2 - (at.X + at.Width / 2)),
        (float)(from.Y + from.Height / 2 - (at.Y + at.Height / 2)),
        0);

    private static Rect BoundsIn(FrameworkElement element, UIElement root) =>
        element.TransformToVisual(root).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    /// <summary>The bubble is still visible in the conversation (not scrolled away).</summary>
    private bool IsOnScreen(FrameworkElement element)
    {
        var r = BoundsIn(element, MessagesScroller);
        return r.Bottom > 0 && r.Top < MessagesScroller.ActualHeight;
    }

    // ───────────── Navigation & zoom ─────────────

    private void Step(int delta)
    {
        var next = _viewerIndex + delta;
        if (Lightbox.Visibility != Visibility.Visible || _viewerClosing || next < 0 || next >= _viewerItems.Count) return;
        FlyImage.Visibility = Visibility.Collapsed;
        _viewerIndex = next;
        _viewerSteppedAt = DateTime.UtcNow;
        // Only the picture that's out of its bubble leaves a gap there.
        if (_viewerSource is not null) _viewerSource.Opacity = _viewerItems[_viewerIndex] == _viewerOpenedFrom ? 0 : 1;
        ShowViewerItem();
    }

    private Point Middle() => new(LightboxScroller.ViewportWidth / 2, LightboxScroller.ViewportHeight / 2);

    /// <summary>
    /// The zoom as far as it has been asked for: a run of notches adds up while the picture travels,
    /// instead of each one chasing the zoom the last brought it to.
    /// </summary>
    private double Asked => _viewerZoomTo ?? LightboxScroller.ZoomFactor;

    private void Zoom(double factor) => Travel(Middle(), Asked * factor);
    private void ZoomToFit() => Travel(Middle(), 1);
    private void ZoomAt(Point at, double factor) => Travel(at, Asked * factor);

    /// <summary>
    /// Takes the picture to a zoom, round the point it was asked for — the one answer to every way of
    /// asking: the wheel, a double-click, Ctrl+/Ctrl−, the menu. A picture still in the air has its
    /// flight re-aimed at it, and one that has landed is walked there by the viewer; both are timed
    /// by <see cref="ZoomBeat"/>, so a zoom does not change character when the flight ends.
    /// </summary>
    private void Travel(Point at, double wanted)
    {
        var shown = LightboxScroller.ZoomFactor;
        var to = Math.Clamp(wanted, LightboxScroller.MinZoomFactor, LightboxScroller.MaxZoomFactor);
        if (Math.Abs(to - shown) < 0.001) return;
        StopGlide();
        var (x, y) = Held(LightboxScroller.HorizontalOffset, LightboxScroller.VerticalOffset, shown, at, to);
        (x, y) = Reachable(to, x, y);
        var beat = ZoomBeat(shown, to);
        if (_viewerFlying)
        {
            // The flight is the animation here: the viewer goes to the target at once — it is not on
            // show — and the picture in the air travels there on the same beat the viewer would use.
            SetView(x, y, to);
            RetargetFlight(to, x, y, beat);
            return;
        }
        if (beat <= TimeSpan.Zero)
        {
            SetView(x, y, to);   // nowhere to travel: it is there
            return;
        }
        _viewerZoomTo = to;
        Glide(shown, at, to, beat);
    }

    /// <summary>
    /// Walks the viewer from where it is to <paramref name="to"/>, holding <paramref name="at"/> in
    /// place at every step: the point is worked out again from each step's own zoom rather than slid
    /// between the two ends, so the picture eases into place without the point drifting on the way.
    /// </summary>
    private void Glide(double from, Point at, double to, TimeSpan beat)
    {
        var offsetX = LightboxScroller.HorizontalOffset;
        var offsetY = LightboxScroller.VerticalOffset;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        // One step per frame the compositor draws, rather than a timer of our own: a dispatcher timer
        // fires on its own clock and lands where it likes within a frame, so the picture moved in
        // uneven jumps — the jitter of every step was visible. This is the frame rate the rest of
        // the window's animation runs at, on whatever display the window is on.
        EventHandler<object>? step = null;
        step = (_, _) =>
        {
            var t = Math.Clamp(clock.Elapsed.TotalMilliseconds / beat.TotalMilliseconds, 0, 1);
            var eased = 1 - Math.Pow(1 - t, 3);   // off the mark quickly, settling into place
            var zoom = from + (to - from) * eased;
            var (x, y) = Held(offsetX, offsetY, from, at, zoom);
            SetView(x, y, zoom);
            if (t < 1) return;
            CompositionTarget.Rendering -= step;
            if (!ReferenceEquals(_viewerZoomStep, step)) return;
            _viewerZoomStep = null;
            _viewerZoomTo = null;   // arrived: from here the viewer's own zoom is the answer
        };
        _viewerZoomStep = step;
        CompositionTarget.Rendering += step;
    }

    // ───────────── How long a zoom takes ─────────────

    /// <summary>
    /// Whether a zoom travels to where it was asked for, or lands there at once (Settings ›
    /// Customization › Smooth zoom). Windows' own animation setting wins over it: with motion turned
    /// off there, nothing here moves, whatever the preference says.
    /// </summary>
    private static bool SmoothZoom { get; set; } = true;

    /// <summary>The stored preference, as far as Windows allows motion.</summary>
    private void ApplyZoomMotion() => SmoothZoom = _ui.SmoothZoom && MotionAllowed();

    /// <summary>
    /// Windows' animations setting, watched: it can be turned off while the app runs — a person
    /// reaching for reduced motion should not have to restart anything — and the switch then follows
    /// it, off and out of reach, with the stored preference kept for when motion comes back.
    /// </summary>
    private Windows.UI.ViewManagement.UISettings? _motion;

    private void FollowMotionSetting()
    {
        var allowed = MotionAllowed();
        SmoothZoomSwitch.IsEnabled = allowed;
        SmoothZoomSwitch.IsOn = _ui.SmoothZoom && allowed;
        // The reason the switch is out of reach is said on its card, only while it is.
        SmoothZoomHint.Visibility = Helpers.Ui.Collapsed(allowed);
        ApplyZoomMotion();
    }

    private void WatchMotionSetting()
    {
        _motion = new Windows.UI.ViewManagement.UISettings();
        _motion.AnimationsEnabledChanged += (_, _) => DispatcherQueue.TryEnqueue(FollowMotionSetting);
    }

    /// <summary>Windows › Accessibility › Visual effects › Animation effects.</summary>
    private static bool MotionAllowed()
    {
        try { return new Windows.UI.ViewManagement.UISettings().AnimationsEnabled; }
        catch (Exception) { return true; }   // no answer from Windows: the app's own setting decides
    }

    /// <summary>The quickest a zoom travels: a wheel notch, 15 per cent.</summary>
    private static readonly TimeSpan QuickestZoom = TimeSpan.FromMilliseconds(90);

    /// <summary>The slowest: a double-click's 2.5 times, and the long end of the range.</summary>
    private static readonly TimeSpan SlowestZoom = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// How long a zoom travels for — as far as it has to go, counted in stops between the two ends
    /// above. One judge for the wheel, the double-click, the shortcuts, the menu and a flight still
    /// in the air, which is what stops a zoom changing character between one and another.
    /// </summary>
    private static TimeSpan ZoomBeat(double from, double to)
    {
        if (!SmoothZoom) return TimeSpan.Zero;   // it lands where it was told
        var stops = Math.Abs(Math.Log2(Math.Max(to, 0.01) / Math.Max(from, 0.01)));
        var span = (SlowestZoom - QuickestZoom).TotalMilliseconds;
        return TimeSpan.FromMilliseconds(Math.Clamp(QuickestZoom.TotalMilliseconds + span * stops,
            QuickestZoom.TotalMilliseconds, SlowestZoom.TotalMilliseconds));
    }

    /// <summary>
    /// How long a drag given mid-flight takes to catch up. Short, because the picture is being held
    /// there: a beat long enough to see is a hand no longer connected to what it holds.
    /// </summary>
    private static readonly TimeSpan PanInFlight = TimeSpan.FromMilliseconds(60);

    /// <summary>The pose put in at once, taking off whatever was moving the picture there.</summary>
    private static void SetPose(Visual visual, CompositionRoundedRectangleGeometry clip, Pose pose)
    {
        visual.StopAnimation("Scale");
        visual.StopAnimation("Translation");
        clip.StopAnimation("Offset");
        clip.StopAnimation("Size");
        clip.StopAnimation("CornerRadius");
        visual.Scale = new Vector3(pose.Scale, pose.Scale, 1);
        visual.Properties.InsertVector3("Translation", pose.Translation);
        clip.Offset = pose.ClipOffset;
        clip.Size = pose.ClipSize;
        clip.CornerRadius = new Vector2(pose.Radius);
    }

    /// <summary>Stops a glide, and forgets the zoom it was on its way to.</summary>
    private void StopGlide()
    {
        if (_viewerZoomStep is { } step) CompositionTarget.Rendering -= step;
        _viewerZoomStep = null;
        _viewerZoomTo = null;
    }

    /// <summary>
    /// The offsets the viewer can be at for a zoom: what it does with anything past the edges of a
    /// picture that has been made bigger. The flight is sent to these, not to what was asked for.
    /// </summary>
    private (double X, double Y) Reachable(double zoom, double x, double y) => (
        Math.Clamp(x, 0, Math.Max(0, LightboxImage.ActualWidth * zoom - LightboxScroller.ViewportWidth)),
        Math.Clamp(y, 0, Math.Max(0, LightboxImage.ActualHeight * zoom - LightboxScroller.ViewportHeight)));

    /// <summary>The view put there at once, with no animation of the viewer's own.</summary>
    private void SetView(double? x, double? y, double? zoom) =>
        LightboxScroller.ChangeView(x, y, zoom is { } f ? (float)f : null, disableAnimation: true);

    /// <summary>
    /// Where the view has to sit for <paramref name="at"/> to stay put while the zoom goes from
    /// <paramref name="from"/> to <paramref name="to"/>: an offset is the zoomed picture's top-left
    /// corner below the view, so the point under <paramref name="at"/> is (offset + at) / from in
    /// the picture, and these offsets leave it in the same place at the new zoom.
    /// </summary>
    private static (double X, double Y) Held(double offsetX, double offsetY, double from, Point at, double to)
    {
        var scale = to / from;
        return ((offsetX + at.X) * scale - at.X, (offsetY + at.Y) * scale - at.Y);
    }

    // ───────────── Zoom and pan with the mouse ─────────────

    /// <summary>
    /// The wheel zooms, around the pointer. It is heard on the picture rather than on the viewer
    /// because the bubbling starts at the picture: handled there, the ScrollViewer never sees the
    /// notch and does not also scroll — at its own zoom the picture fits its box, so a notch has no
    /// other meaning here anyway.
    /// </summary>
    private void LightboxImage_WheelChanged(object sender, PointerRoutedEventArgs e) => WheelZoom(e);

    /// <summary>The same notch over the dimmed area beside the picture, which the picture never sees.</summary>
    private void LightboxScroller_WheelChanged(object sender, PointerRoutedEventArgs e)
    {
        // Not by e.Handled: the ScrollViewer marks the notch handled itself whether or not there was
        // anything to scroll, so only where it came from says whether the picture has already zoomed.
        if (ReferenceEquals(e.OriginalSource, LightboxImage)) return;
        WheelZoom(e);
    }

    private void WheelZoom(PointerRoutedEventArgs e)
    {
        if (!Zoomable || Lightbox.Visibility != Visibility.Visible || _viewerClosing) return;
        var point = e.GetCurrentPoint(LightboxScroller);
        var delta = point.Properties.MouseWheelDelta;
        if (delta == 0) return;
        ZoomAt(point.Position, delta > 0 ? 1.15 : 1 / 1.15);   // a notch is 15 per cent
        e.Handled = true;
    }

    /// <summary>A drag moves the picture, which is only possible once it is bigger than the viewer.</summary>
    private void LightboxScroller_Pressed(object sender, PointerRoutedEventArgs e)
    {
        _viewerPanned = false;   // a new gesture: whether it ends as a click is decided from here
        _viewerPanning = false;
        if (Lightbox.Visibility != Visibility.Visible || _viewerClosing) return;
        StopGlide();   // a drag or a click takes the picture over from a zoom that is still easing
        if (!Zoomable || LightboxScroller.ZoomFactor < 1.01) return;   // all on screen: nothing to reach
        var point = e.GetCurrentPoint(LightboxScroller);
        if (!point.Properties.IsLeftButtonPressed) return;
        _viewerPanning = true;
        _viewerPanFrom = point.Position;
        _viewerPanX = LightboxScroller.HorizontalOffset;
        _viewerPanY = LightboxScroller.VerticalOffset;
    }

    private void LightboxScroller_Moved(object sender, PointerRoutedEventArgs e)
    {
        if (!_viewerPanning) return;
        var at = e.GetCurrentPoint(LightboxScroller).Position;
        var dx = at.X - _viewerPanFrom.X;
        var dy = at.Y - _viewerPanFrom.Y;
        if (!_viewerPanned)
        {
            // It has to move first: a click or a double-click on the picture is not a drag, and
            // capturing the pointer on the press would take those away from it.
            if (Math.Abs(dx) <= 2 && Math.Abs(dy) <= 2) return;
            _viewerPanned = true;
            LightboxScroller.CapturePointer(e.Pointer);
        }
        // The picture follows the hand: dragging it right brings in what was off to the left.
        var (x, y) = Reachable(LightboxScroller.ZoomFactor, _viewerPanX - dx, _viewerPanY - dy);
        SetView(x, y, null);
        RetargetFlight(LightboxScroller.ZoomFactor, x, y, SmoothZoom ? PanInFlight : TimeSpan.Zero);
    }

    private void LightboxScroller_Released(object sender, PointerRoutedEventArgs e)
    {
        if (!_viewerPanning) return;
        _viewerPanning = false;
        if (_viewerPanned) LightboxScroller.ReleasePointerCapture(e.Pointer);
    }

    private void LightboxScroller_Lost(object sender, PointerRoutedEventArgs e) => _viewerPanning = false;

    /// <summary>What is shown can be zoomed and pushed around: everything but a sticker.</summary>
    private bool Zoomable => _viewerItems.Count > 0 && _viewerItems[_viewerIndex].Kind != MessageKind.Sticker;

    private bool CanZoomIn => Zoomable && LightboxScroller.ZoomFactor < LightboxScroller.MaxZoomFactor - 0.01;
    private bool CanZoomOut => Zoomable && LightboxScroller.ZoomFactor > LightboxScroller.MinZoomFactor + 0.01;

    /// <summary>Right-click menu: zoom items are greyed out at the limits.</summary>
    private void LightboxMenu_Opening(object? sender, object e)
    {
        LightboxZoomInItem.IsEnabled = CanZoomIn;
        LightboxZoomOutItem.IsEnabled = CanZoomOut;
    }

    private bool _viewerReady;

    /// <summary>
    /// One-time setup: rounded corners that follow the picture's size, the mouse's zoom and pan
    /// (which the ScrollViewer does not do), and the shortcuts Ctrl+/Ctrl- (main row or numpad),
    /// Ctrl+0, Ctrl+C, Ctrl+S while the viewer is open.
    /// </summary>
    private void EnsureViewerSetup()
    {
        if (_viewerReady) return;
        // FinishClose stops Translation even when decoding failed before a flight ever started.
        ElementCompositionPreview.SetIsTranslationEnabled(FlyImage, true);
        _viewerReady = true;
        LightboxImage.SizeChanged += (_, e) => RoundCorners(LightboxImage, e.NewSize.Width, e.NewSize.Height);
        FlyCanvas.SizeChanged += (_, _) => ClipFlightCanvas();

        // A ScrollViewer zooms under a pinch and pans under a finger; with a mouse it takes the
        // wheel as a scroll and drags nothing, so the picture could not be zoomed or moved from a
        // desktop at all. The wheel goes on the picture, ahead of the viewer in the bubbling, so the
        // notch zooms instead of scrolling; the drag is heard on the viewer with handledEventsToo,
        // since the ScrollViewer has seen — and often handled — those by the time they are routed.
        LightboxImage.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(LightboxImage_WheelChanged), handledEventsToo: true);
        LightboxScroller.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(LightboxScroller_WheelChanged), handledEventsToo: true);
        LightboxScroller.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(LightboxScroller_Pressed), handledEventsToo: true);
        LightboxScroller.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(LightboxScroller_Moved), handledEventsToo: true);
        LightboxScroller.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(LightboxScroller_Released), handledEventsToo: true);
        LightboxScroller.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(LightboxScroller_Lost), handledEventsToo: true);
        LightboxScroller.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(LightboxScroller_Lost), handledEventsToo: true);

        void Add(VirtualKey key, Action action)
        {
            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = VirtualKeyModifiers.Control };
            accelerator.Invoked += (_, args) =>
            {
                if (Lightbox.Visibility != Visibility.Visible) return;
                args.Handled = true;
                action();
            };
            Lightbox.KeyboardAccelerators.Add(accelerator);
        }
        const VirtualKey OemPlus = (VirtualKey)0xBB, OemMinus = (VirtualKey)0xBD;
        Add(OemPlus, () => { if (CanZoomIn) Zoom(1.5); });
        Add(VirtualKey.Add, () => { if (CanZoomIn) Zoom(1.5); });
        Add(OemMinus, () => { if (CanZoomOut) Zoom(1 / 1.5); });
        Add(VirtualKey.Subtract, () => { if (CanZoomOut) Zoom(1 / 1.5); });
        Add(VirtualKey.Number0, ZoomToFit);
        Add(VirtualKey.C, () =>
        {
            // Let a caption text selection copy as text.
            if (LightboxCaption.SelectedText.Length == 0) LightboxCopy_Click(this, new RoutedEventArgs());
        });
        Add(VirtualKey.S, () => LightboxSave_Click(this, new RoutedEventArgs()));
    }

    // ───────────── Event handlers ─────────────

    private void LightboxScroller_SizeChanged(object sender, SizeChangedEventArgs e) => FitViewerImage();

    /// <summary>Clicks on the dimmed area close the viewer; the picture, arrows and caption swallow theirs.</summary>
    /// <summary>When an arrow last stepped to another picture.</summary>
    private DateTime _viewerSteppedAt;

    private void Lightbox_BackgroundTapped(object sender, TappedRoutedEventArgs e)
    {
        // A drag that ends over the dimmed area is not a click to close it.
        if (_viewerPanned) return;
        // Stepping onto the first or last picture hides the arrow that was clicked, and the same
        // click then lands on the background behind it: that isn't a click to close.
        if ((DateTime.UtcNow - _viewerSteppedAt).TotalMilliseconds < 400) return;
        CloseViewer();
    }

    private void LightboxEat_Tapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;

    private void LightboxImage_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (!Zoomable) return;
        if (LightboxScroller.ZoomFactor > 1.05)
        {
            ZoomToFit();
            return;
        }
        // Around the point that was double-clicked, travelling there like any other zoom.
        ZoomAt(e.GetPosition(LightboxScroller), 2.5);
    }

    private void LightboxZoomIn_Click(object sender, RoutedEventArgs e) => Zoom(1.5);
    private void LightboxZoomOut_Click(object sender, RoutedEventArgs e) => Zoom(1 / 1.5);
    private void LightboxPrev_Click(object sender, RoutedEventArgs e) => Step(-1);
    private void LightboxNext_Click(object sender, RoutedEventArgs e) => Step(1);

    private void LightboxClose_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        CloseViewer();
    }

    private void LightboxPrev_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        Step(-1);
    }

    private void LightboxNext_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        Step(1);
    }

    private void LightboxOpen_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentViewerPath() is { } path) MediaActions.OpenExternally(path);
    }

    private async void LightboxCopy_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentViewerPath() is not { } path) return;
        await MediaActions.CopyImageAsync(path);
        FlashViewerStatus(Helpers.Loc.T("text.copied"));
    }

    private async void LightboxSave_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentViewerPath() is not { } path) return;
        if (await MediaActions.SaveAsAsync(this, path, _viewerItems[_viewerIndex])) FlashViewerStatus(Helpers.Loc.T("text.saved"));
    }

    private string? CurrentViewerPath() =>
        _viewerItems.Count > 0 && _viewerItems[_viewerIndex].MediaPath is { } p && File.Exists(p) ? p : null;

    /// <summary>Briefly shows "Copied"/"Saved" in a pill near the bottom, then fades it away.</summary>
    private async void FlashViewerStatus(string text)
    {
        LightboxToastText.Text = text;
        LightboxToast.Opacity = 1;
        await Task.Delay(1400);
        if (LightboxToastText.Text == text) LightboxToast.Opacity = 0;
    }
}
