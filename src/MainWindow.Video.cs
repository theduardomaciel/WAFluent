using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Media.Playback;
using WhatsAppNative.Helpers;
using WhatsAppNative.Models;
using WhatsAppNative.Services;

namespace WhatsAppNative;

/// <summary>
/// The video lightbox, like the photo one: the picture in the cell springs out of the cell to
/// the video's own shape (rounded, no black bars, at most 75% of the window's height) while the
/// chat dims, and flies back in on close. A click outside closes it, a click on it plays/pauses, a
/// double-click (or the button, or F) goes full screen. Our own bar replaces Windows' controls:
/// play on the left, seek, volume always shown and full screen on the right. GIFs loop, muted,
/// without the bar.
/// </summary>
public sealed partial class MainWindow
{
    private DispatcherTimer? _videoTimer;
    private bool _videoSeeking;   // the seek bar is being moved by us, not the user
    private bool _videoIsGif;
    private bool _videoFullScreen;
    private bool _videoClosing;
    private FrameworkElement? _videoSource;   // the cell it came out of
    private VideoPoster.Still? _videoStill;   // the picture that cell holds: what flies, both ways
    private string? _videoPath;               // the file being shown, and the message it came from
    private Message? _videoMessage;
    private int _videoFlight;                 // the flight under way; older ones ignore themselves
    private bool _videoFlying;                // a still is on its way out of its cell
    private bool _videoLanded;                // ...and it has got there
    private bool _videoOpened;                // the player has a frame to show
    private bool _videoShown;                 // the player is up (the still has handed over)

    private void OpenVideo(Message m, FrameworkElement? from = null)
    {
        if (m.MediaPath is not { } path) return;
        AudioPlayback.Stop();   // one thing playing at a time
        _videoIsGif = m.IsGif;
        _videoSource = from;
        _videoClosing = false;
        // The still is the cell's own picture only when the cell has none of the sender's: with
        // one, the cell shows that, and the flight would start and end on a picture it doesn't hold.
        _videoStill = string.IsNullOrEmpty(m.Thumb) ? VideoPoster.Cached(path) : null;
        _videoPath = path;
        _videoMessage = m;
        // A player already opened for this file (Helpers/VideoPreload.cs) when there is one: opening
        // takes about half a second, longer than the flight, so this is what makes a second viewing —
        // or the next video of its album — ready by the time the picture lands. It comes paused, at
        // its start, with its first frame decoded.
        var player = VideoPreload.Take(path);
        if (player is null)
        {
            player = new MediaPlayer
            {
                Source = MediaSource.CreateFromUri(new Uri(path)),
                // A still starts the video where the still is (frame zero): it runs from the handover.
                AutoPlay = _videoStill is null,
            };
        }
        // A kept player is ready already, so its MediaOpened has been and gone; a fresh one raises it.
        var ready = player.PlaybackSession is { NaturalVideoWidth: > 0, NaturalVideoHeight: > 0 };
        if (!ready) player.MediaOpened += (_, _) => DispatcherQueue.TryEnqueue(VideoOpened);
        player.MediaFailed += (_, _) => DispatcherQueue.TryEnqueue(VideoOpened);
        player.IsLoopingEnabled = m.IsGif;
        player.IsMuted = m.IsGif;
        player.Volume = VideoVolume.Value / 100;
        player.PlaybackSession.PlaybackStateChanged += (_, _) => DispatcherQueue.TryEnqueue(UpdateVideoBar);
        VideoPlayer.SetMediaPlayer(player);
        VideoBar.Visibility = m.IsGif ? Visibility.Collapsed : Visibility.Visible;
        VideoFullScreenIcon.Glyph = "\uE740";

        // Nothing shows until it knows its shape. The still's shape is the video's own (it was
        // taken from the file), so the box can be built before the player opens — which is what
        // lets the picture in the cell start flying at the click instead of after a black beat.
        Settle(VideoFrame, false);
        Settle(VideoFlyImage, false);
        VideoPlayer.Visibility = Visibility.Visible;
        VideoFrame.IsHitTestVisible = false;   // nothing to press until the picture has landed
        VideoViewer.Visibility = Visibility.Visible;
        // Measured now, so the box (and the flight that lands on it) is worked out from the size it
        // will really have: the viewer was hidden until this line, and a hidden element measures
        // nothing — which left FitVideo with nothing to size the player against.
        VideoViewer.UpdateLayout();
        if (_videoStill is { Width: > 0, Height: > 0 } still) FitVideo(still.Width, still.Height);
        else FitVideo(m.MediaWidth, m.MediaHeight);
        VideoScrim.Opacity = 1;
        if (_videoStill is not null && from is { IsLoaded: true } cell && IsOnScreen(cell)) FlyStillOut(cell);
        // A player that was ready before the click has no MediaOpened left to raise.
        if (ready) DispatcherQueue.TryEnqueue(VideoOpened);
        _videoTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _videoTimer.Tick -= VideoTimer_Tick;
        _videoTimer.Tick += VideoTimer_Tick;
        _videoTimer.Start();
        VideoPlayButton.Focus(FocusState.Pointer);   // keyboard shortcuts work, no focus outline
    }

    private void VideoOpened()
    {
        // Once, whether it opened or failed (a failure still shows the bar, and the still stays).
        if (VideoViewer.Visibility != Visibility.Visible || _videoClosing || _videoOpened) return;
        _videoOpened = true;
        // It is left on its first frame, not played: a still's flight takes the player out of the
        // tree (FlyStillOut), so a video started here played to nobody and the picture landed on it
        // hundreds of milliseconds in — every video lost its opening frames, and with them the one
        // frame the cell's picture was. It starts where the still ends (Reveal), which is also
        // where the sound should start.
        if (_videoStill is null)
        {
            // No picture to fly (a video Windows can't take a frame from, or a cell that has no
            // still yet): the player itself comes out of the cell, as it did before, and its own
            // frames are what the flight shows — so there it runs from here.
            Play();
            FitVideo();
            VideoViewer.UpdateLayout();
            Settle(VideoFrame, true);
            VideoFrame.IsHitTestVisible = true;
            _videoShown = true;
            if (_videoSource is { IsLoaded: true } from && IsOnScreen(from)) FlyVideo(from, opening: true);
            else PopVideo(opening: true);
            return;
        }
        // The box came from the file's own shape, so the frames agree with it: no re-fit under the
        // still, which would move the picture the user is already watching.
        if (!_videoFlying)
        {
            _videoShown = true;   // nowhere to fly from: it just comes up, as it did before
            VideoBar.Opacity = 1;
            VideoFrame.IsHitTestVisible = true;
            Play();   // it is the picture on screen from the first frame: no still to wait for
            PopVideo(opening: true);
        }
        else if (_videoLanded) Reveal();
    }

    private void CloseVideo()
    {
        if (VideoViewer.Visibility != Visibility.Visible || _videoClosing) return;
        if (_videoFullScreen) SetVideoFullScreen(false);
        _videoClosing = true;
        _videoTimer?.Stop();
        VideoPlayer.MediaPlayer?.Pause();
        VideoScrim.Opacity = 0;
        var home = _videoSource is { IsLoaded: true } cell && IsOnScreen(cell) ? _videoSource : null;
        if (home is not null && _videoStill is not null) FlyStillHome(home);
        else if (home is not null && _videoShown) FlyVideo(home, opening: false);
        else PopVideo(opening: false);
    }

    private void FinishCloseVideo()
    {
        if (VideoPlayer.MediaPlayer is { } player)
        {
            VideoPlayer.SetMediaPlayer(null);
            // Kept for a second viewing rather than thrown away: opening it again is 450–500 ms.
            if (_videoPath is { } path) VideoPreload.Keep(path, player);
            else player.Dispose();
            // And the video most likely to be next is opened while the chat is back (and nothing of
            // ours is playing, so it costs the video that just finished nothing).
            Prefetch(_videoMessage);
        }
        var visual = ElementCompositionPreview.GetElementVisual(VideoPlayer);
        visual.Scale = Vector3.One;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        VideoBar.Opacity = 1;
        Settle(VideoFlyImage, false);
        VideoFlyImage.Source = null;
        VideoFlyImage.Visibility = Visibility.Collapsed;
        VideoPlayer.Visibility = Visibility.Visible;
        VideoBar.Opacity = 1;
        VideoFrame.IsHitTestVisible = true;
        Settle(VideoFrame, false);
        if (_videoSource is not null) _videoSource.Opacity = 1;
        _videoSource = null;
        _videoStill = null;
        _videoPath = null;
        _videoMessage = null;
        _videoFlying = false;
        _videoLanded = false;
        _videoOpened = false;
        _videoShown = false;
        VideoViewer.Visibility = Visibility.Collapsed;
        _videoClosing = false;
    }

    // ───── The flight, as the photos' (MainWindow.Lightbox.cs) ─────

    /// <summary>
    /// For a video with no still to fly: the player itself grows out of (or shrinks back into) its
    /// cell, cropped as the cell shows it — the whole frame scaled to cover the cell, and a rounded
    /// window opening from the cell's crop of it to the whole video. A cell crops every item of an
    /// album to its shape, so a player that only scaled out of it showed its whole frame at once,
    /// over the cells around it. The bar fades after.
    /// </summary>
    private void FlyVideo(FrameworkElement bubble, bool opening)
    {
        var full = BoundsIn(VideoPlayer, VideoViewer);
        var from = BoundsIn(bubble, VideoViewer);
        if (full.Width < 1 || from.Width < 1)
        {
            if (opening) PopVideo(true); else FinishCloseVideo();
            return;
        }

        bubble.Opacity = 0;   // the video has "left" its tile
        VideoBar.Opacity = 0;

        ElementCompositionPreview.SetIsTranslationEnabled(VideoPlayer, true);
        var visual = ElementCompositionPreview.GetElementVisual(VideoPlayer);
        // A finished flight stays bound to what it moved, so the next one would start where the
        // last ended; the old ones come off first, and then this one's first pose goes in.
        visual.StopAnimation("Scale");
        visual.StopAnimation("Translation");
        visual.CenterPoint = new Vector3((float)full.Width / 2, (float)full.Height / 2, 0);
        var clip = ClipOf(visual);
        var tile = BubblePose(from, full, cropped: true, corner: CornerOf(bubble));
        if (opening)
        {
            visual.Scale = new Vector3(tile.Scale, tile.Scale, 1);
            visual.Properties.InsertVector3("Translation", tile.Translation);
            clip.Offset = tile.ClipOffset;
            clip.Size = tile.ClipSize;
            clip.CornerRadius = new Vector2(tile.Radius);
        }

        var c = visual.Compositor;
        var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
        AnimateTo(visual, clip, opening ? FullPose(full) : tile, spring: opening);
        batch.End();
        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (opening)
            {
                if (!_videoClosing) VideoBar.Opacity = 1;
            }
            else
            {
                FinishCloseVideo();
            }
        });
    }

    // ───── The flight: the cell's picture, out of its cell and back ─────

    // The still is what moves, not the player, and it is the picture the cell itself holds (a
    // frame of the video, of the video's own shape — Helpers/VideoPoster.cs). It is there at the
    // click, so the flight starts at once instead of after the player opens, leaving no black beat
    // between the dimming and the picture; and it is the same picture at both ends, so the return
    // lands on the cell it belongs to rather than on some frame minutes away from it. The player
    // is on the screen only while it is the picture: a frame it has presented is not something an
    // ancestor's opacity takes away, so it is taken out of the tree for both flights and put back
    // under the still when the picture arrives. Its bar is not the player's: it is drawn over the
    // still, so the video can be paused, seeked and made full screen the moment the flight ends,
    // without waiting for the player to open.

    /// <summary>The cell's picture springs out of the cell and lands on the box the video opens into.</summary>
    private void FlyStillOut(FrameworkElement cell)
    {
        if (_videoStill is not { Aspect: > 0 } still) return;
        VideoViewer.UpdateLayout();
        var box = VideoBox();
        var canvas = Cover(box, still.Aspect);
        if (canvas.Width < 1)
        {
            // Left in app.log: a flight that never happens is worth a line to look at.
            AppLog.Write($"no open flight: box {box.Width}x{box.Height} from player {VideoPlayer.Width}x{VideoPlayer.Height}, viewer {VideoViewer.ActualWidth}x{VideoViewer.ActualHeight}");
            return;   // too small to fly: the frames appear when the player opens
        }
        _videoFlying = true;
        _videoLanded = false;
        VideoPlayer.Visibility = Visibility.Collapsed;   // it comes back when the still lands

        var flight = ++_videoFlight;
        var (visual, clip) = StillFlight(still, canvas, BubblePose(BoundsIn(cell, VideoViewer), canvas, cropped: true, corner: CornerOf(cell)));
        Settle(VideoFlyImage, true);   // it is the cell's own picture: it starts where that one was
        cell.Opacity = 0;   // the picture has "left" its cell
        VideoBar.Opacity = 0;
        var batch = visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        AnimateTo(visual, clip, BubblePose(box, canvas, cropped: true, corner: CornerRadius), spring: true);
        batch.End();
        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (flight == _videoFlight) HandOver();
        });
    }

    /// <summary>The cell's picture takes the video's place and shrinks back into its cell.</summary>
    private void FlyStillHome(FrameworkElement cell)
    {
        if (_videoStill is not { Aspect: > 0 } still)
        {
            FinishCloseVideo();
            return;
        }
        var box = VideoBox();
        var canvas = Cover(box, still.Aspect);
        if (canvas.Width < 1)
        {
            AppLog.Write($"no close flight: box {box.Width}x{box.Height} from player {VideoPlayer.Width}x{VideoPlayer.Height}, viewer {VideoViewer.ActualWidth}x{VideoViewer.ActualHeight}");
            FinishCloseVideo();
            return;
        }

        // A player that has frames is taken off the screen outright, not faded: what it presents is
        // not the element's to hide — a video that had started went on showing at full size over the
        // picture shrinking beneath it, so only a close before it started ever looked right. The
        // still is the picture the cell holds, and it takes the video's place where the flight
        // begins; its first frame is the video's own, so it is usually the same picture as well.
        VideoPlayer.Visibility = Visibility.Collapsed;   // the video's surface goes with it
        VideoBar.Opacity = 0;
        VideoFrame.IsHitTestVisible = false;

        // A still that has landed starts this one from the box; one still on its way out of the
        // cell keeps its place and goes home from there, so closing mid-flight doesn't jump.
        var (visual, clip) = StillFlight(still, canvas,
            _videoLanded ? BubblePose(box, canvas, cropped: true, corner: CornerRadius) : null);
        Settle(VideoFlyImage, true);

        var flight = ++_videoFlight;
        var batch = visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        AnimateTo(visual, clip, BubblePose(BoundsIn(cell, VideoViewer), canvas, cropped: true, corner: CornerOf(cell)), spring: false);
        batch.End();
        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (flight == _videoFlight) FinishCloseVideo();
        });
    }

    /// <summary>
    /// The still, laid out to cover <paramref name="canvas"/> and set to <paramref name="pose"/> at
    /// once (where a flight starts). Without a pose it is left where it is, mid-flight.
    /// </summary>
    private (Visual Visual, CompositionRoundedRectangleGeometry Clip) StillFlight(VideoPoster.Still still, Rect canvas, Pose? pose)
    {
        VideoFlyImage.Source = still.Picture;
        VideoFlyImage.Width = canvas.Width;
        VideoFlyImage.Height = canvas.Height;
        Canvas.SetLeft(VideoFlyImage, canvas.X);
        Canvas.SetTop(VideoFlyImage, canvas.Y);
        VideoFlyImage.Visibility = Visibility.Visible;
        // The picture's own size is known here (a Canvas keeps its child's last measured size).
        VideoFlyImage.UpdateLayout();

        ElementCompositionPreview.SetIsTranslationEnabled(VideoFlyImage, true);
        var visual = ElementCompositionPreview.GetElementVisual(VideoFlyImage);
        var clip = ClipOf(visual);
        if (pose is not { } at) return (visual, clip);

        // A flight that has finished stays bound to what it moved, so the next one would start
        // where the last ended: the old ones come off first, then this one's first pose goes in.
        visual.StopAnimation("Scale");
        visual.StopAnimation("Translation");
        visual.CenterPoint = new Vector3((float)canvas.Width / 2, (float)canvas.Height / 2, 0);
        visual.Scale = new Vector3(at.Scale, at.Scale, 1);
        visual.Properties.InsertVector3("Translation", at.Translation);
        clip.Offset = at.ClipOffset;
        clip.Size = at.ClipSize;
        clip.CornerRadius = new Vector2(at.Radius);
        return (visual, clip);
    }

    /// <summary>
    /// The still has landed. The bar comes up over it at once — the picture it is drawn on is the
    /// video's own first frame, so there is nothing to wait for — and the video replaces it behind
    /// as soon as it has a frame, which may be sooner or later than this.
    /// </summary>
    private void HandOver()
    {
        if (_videoClosing) return;
        _videoLanded = true;
        Settle(VideoFrame, true);
        VideoBar.Opacity = 1;
        VideoFrame.IsHitTestVisible = true;   // pause, seek, full screen: from here on
        if (_videoOpened) Reveal();
    }

    /// <summary>
    /// The video takes the still's place, from its own first frame: it starts here rather than at the
    /// click, so the still dissolves into the picture it was — and the picture only leaves once the
    /// player is showing frames, since a player that has just been started can hold a blank surface
    /// for a moment, and the still is the same picture and can cover it.
    /// </summary>
    private void Reveal()
    {
        if (_videoShown || _videoClosing) return;
        _videoShown = true;
        VideoPlayer.Visibility = Visibility.Visible;   // under the still, which covers the same box
        Play();
        FadeStillOff();
    }

    /// <summary>The longest the still is held waiting for the video's first frames before it goes anyway.</summary>
    private static readonly TimeSpan StillPatience = TimeSpan.FromMilliseconds(300);

    /// <summary>How far into the video its clock must have got before the still goes: a frame or two.</summary>
    private static readonly TimeSpan StillCover = TimeSpan.FromMilliseconds(32);

    /// <summary>
    /// Fades the still off once the video's clock has moved — frames presented — so the cell's picture
    /// turns into that same frame running instead of into a blank surface. The still is the video's
    /// first frame, and the cover is a frame or two, so what it hides is the picture it already is.
    /// </summary>
    private void FadeStillOff()
    {
        var flight = _videoFlight;
        var waited = TimeSpan.Zero;
        var poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        poll.Tick += (_, _) =>
        {
            // The close flight owns the still from the moment a close starts: it must not fade under it.
            if (_videoClosing || flight != _videoFlight)
            {
                poll.Stop();
                return;
            }
            waited += poll.Interval;
            // A file that never starts playing (broken, or no decoder) still gives the picture back,
            // which is all its cell had before any of this.
            if (VideoPlayer.MediaPlayer?.PlaybackSession is not { } session || session.Position >= StillCover || waited >= StillPatience)
            {
                poll.Stop();
                FadeTo(VideoFlyImage, 0);
            }
        };
        poll.Start();
    }

    /// <summary>
    /// The video runs once it is the picture on screen: it waited on its first frame, which is the
    /// frame the still carries, so what the still dissolves into is the picture it already was.
    /// </summary>
    private void Play() => VideoPlayer.MediaPlayer?.Play();

    /// <summary>
    /// Opens the video nearest this one in time — the other video of its album, or of its chat — so
    /// that it is ready if it is what gets clicked next (Helpers/VideoPreload.cs holds two at most).
    /// </summary>
    private void Prefetch(Message? watched)
    {
        if (watched is null || ViewModel.SelectedChat is not { } chat) return;
        var album = chat.Messages.FirstOrDefault(m => m.AlbumItems?.Any(i => i.Id == watched.Id) == true)?.AlbumItems;
        IEnumerable<Message> among = album ?? chat.Messages;
        var next = among
            .Where(m => m.Id != watched.Id && m.Kind == MessageKind.Video && m.MediaPath is { } file && File.Exists(file))
            .OrderBy(m => Math.Abs(m.UnixTs - watched.UnixTs))
            .FirstOrDefault();
        if (next?.MediaPath is { } path) VideoPreload.Warm(path);
    }

    /// <summary>
    /// Where the video sits in the viewer: it is centred there, at the size <see cref="FitVideo"/>
    /// gave it, so this is known even with the player off the screen for a flight (a collapsed
    /// element measures nothing, and a flight takes the player off the screen).
    /// </summary>
    private Rect VideoBox() => new(
        (VideoViewer.ActualWidth - VideoPlayer.Width) / 2,
        (VideoViewer.ActualHeight - VideoPlayer.Height) / 2,
        VideoPlayer.Width,
        VideoPlayer.Height);

    /// <summary>The picture laid out to cover <paramref name="box"/>, keeping its own proportions.</summary>
    private static Rect Cover(Rect box, double aspect)
    {
        if (aspect <= 0 || box.Width <= 0 || box.Height <= 0) return box;
        // Wider than the box: it fills the height. Taller: it fills the width.
        var (width, height) = aspect >= box.Width / box.Height ? (box.Height * aspect, box.Height) : (box.Width, box.Width / aspect);
        return new Rect(box.X + (box.Width - width) / 2, box.Y + (box.Height - height) / 2, width, height);
    }

    /// <summary>The roundest corner of a cell (a window has one radius; a group's outer corners are rounder).</summary>
    private static double CornerOf(FrameworkElement cell) => cell is Grid grid
        ? Math.Max(Math.Max(grid.CornerRadius.TopLeft, grid.CornerRadius.TopRight),
                   Math.Max(grid.CornerRadius.BottomLeft, grid.CornerRadius.BottomRight))
        : BubbleCornerRadius;

    /// <summary>A picture shown (or hidden) at once, taking off a fade that is still running.</summary>
    private static void Settle(UIElement element, bool shown)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Opacity");
        // Both, and the visual after the element: a fade that has finished leaves the visual where
        // it ended and is still bound to the property, and writing the element's own Opacity to the
        // value it already has (which is what it is when only a fade moved it) pushes nothing —
        // which left the still of the closing flight invisible, at the 0 the hand-over faded it to.
        element.Opacity = shown ? 1 : 0;
        visual.Opacity = shown ? 1 : 0;
    }

    /// <summary>A straight fade, for handing one picture over to another.</summary>
    private static void FadeTo(UIElement element, float to)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1f, to);
        fade.Duration = TimeSpan.FromMilliseconds(140);
        visual.StartAnimation("Opacity", fade);
    }

    /// <summary>No bubble to fly from or to: a small zoom and fade.</summary>
    private void PopVideo(bool opening)
    {
        var visual = ElementCompositionPreview.GetElementVisual(VideoFrame);
        visual.CenterPoint = new Vector3((float)VideoFrame.ActualWidth / 2, (float)VideoFrame.ActualHeight / 2, 0);
        var c = visual.Compositor;
        var scale = c.CreateVector3KeyFrameAnimation();
        if (opening) scale.InsertKeyFrame(0f, new Vector3(0.92f, 0.92f, 1));
        scale.InsertKeyFrame(1f, opening ? Vector3.One : new Vector3(0.92f, 0.92f, 1));
        scale.Duration = TimeSpan.FromMilliseconds(200);
        var fade = c.CreateScalarKeyFrameAnimation();
        if (opening) fade.InsertKeyFrame(0f, 0f);
        fade.InsertKeyFrame(1f, opening ? 1f : 0f);
        fade.Duration = TimeSpan.FromMilliseconds(200);
        var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
        visual.StartAnimation("Scale", scale);
        visual.StartAnimation("Opacity", fade);
        batch.End();
        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Scale");
            visual.Opacity = 1;
            visual.Scale = Vector3.One;
            if (!opening) FinishCloseVideo();
        });
    }

    // ───── Size and full screen ─────

    /// <summary>Sizes the frame to the video's own shape, as big as fits.</summary>
    private void FitVideo()
    {
        if (VideoPlayer.MediaPlayer?.PlaybackSession is { NaturalVideoWidth: > 0, NaturalVideoHeight: > 0 } session)
            FitVideo(session.NaturalVideoWidth, session.NaturalVideoHeight);
    }

    private void FitVideo(double width, double height)
    {
        if (width <= 0 || height <= 0 || VideoViewer.ActualWidth <= 0) return;
        // Full screen: edge to edge. Otherwise at most 75% of the height, clear of the sides, 2x its size.
        var maxWidth = _videoFullScreen ? VideoViewer.ActualWidth : Math.Max(200, VideoViewer.ActualWidth - 280);
        var maxHeight = _videoFullScreen ? VideoViewer.ActualHeight : Math.Max(150, VideoViewer.ActualHeight * 0.75);
        var scale = Math.Min(maxWidth / width, maxHeight / height);
        if (!_videoFullScreen) scale = Math.Min(2, scale);
        VideoPlayer.Width = Math.Round(width * scale);
        VideoPlayer.Height = Math.Round(height * scale);
        // Narrow (portrait) videos: the bar keeps a usable width, overhanging the sides.
        VideoFrame.Width = Math.Max(VideoPlayer.Width, _videoIsGif ? 0 : 480);
        VideoFrame.Height = VideoPlayer.Height;
        RoundVideoCorners();
    }

    /// <summary>Rounded like the photos, square in full screen.</summary>
    private void RoundVideoCorners()
    {
        var geometry = ClipOf(ElementCompositionPreview.GetElementVisual(VideoPlayer));
        geometry.Offset = Vector2.Zero;   // a flight leaves the window where it landed
        geometry.Size = new Vector2((float)VideoPlayer.Width, (float)VideoPlayer.Height);
        geometry.CornerRadius = new Vector2(_videoFullScreen ? 0 : CornerRadius);
    }

    /// <summary>The rounded rectangle the player draws within: its corners, and in a flight its crop window.</summary>
    private static CompositionRoundedRectangleGeometry ClipOf(Visual visual)
    {
        if (visual.Clip is CompositionGeometricClip { Geometry: CompositionRoundedRectangleGeometry kept }) return kept;
        var geometry = visual.Compositor.CreateRoundedRectangleGeometry();
        visual.Clip = visual.Compositor.CreateGeometricClip(geometry);
        return geometry;
    }

    private void SetVideoFullScreen(bool on)
    {
        _videoFullScreen = on;
        AppWindow.SetPresenter(on ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Default);
        // Over the title bar too.
        Grid.SetRow(VideoViewer, on ? 0 : 1);
        Grid.SetRowSpan(VideoViewer, on ? 2 : 1);
        VideoCloseButton.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        VideoFullScreenIcon.Glyph = on ? "\uE73F" : "\uE740";
        ToolTipService.SetToolTip(VideoFullScreenButton, on ? Helpers.Loc.T("text.exitFullScreenF") : Helpers.Loc.T("text.fullScreenF"));
        DispatcherQueue.TryEnqueue(FitVideo);
    }

    private void VideoViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (VideoViewer.Visibility == Visibility.Visible) FitVideo();
    }

    // ───── The bar ─────

    private void VideoTimer_Tick(object? sender, object e) => UpdateVideoBar();

    private void UpdateVideoBar()
    {
        if (VideoPlayer.MediaPlayer?.PlaybackSession is not { } session) return;
        var total = session.NaturalDuration.TotalSeconds;
        var now = session.Position.TotalSeconds;
        _videoSeeking = true;
        VideoSeek.Maximum = Math.Max(0.01, total);
        VideoSeek.Value = Math.Min(now, VideoSeek.Maximum);
        _videoSeeking = false;
        VideoTime.Text = $"{Clock(now)} / {Clock(total)}";
        var playing = session.PlaybackState == MediaPlaybackState.Playing;
        VideoPlayIcon.Glyph = playing ? "\uE769" : "\uE768";
        var muted = VideoPlayer.MediaPlayer.IsMuted || VideoVolume.Value == 0;
        VideoVolumeIcon.Glyph = muted ? "\uE74F" : "\uE767";
    }

    private static string Clock(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
    }

    private void TogglePlay()
    {
        if (VideoPlayer.MediaPlayer is not { } player) return;
        if (player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing) player.Pause();
        else
        {
            // At the end, play again from the start.
            if (player.PlaybackSession.NaturalDuration - player.PlaybackSession.Position < TimeSpan.FromMilliseconds(250))
                player.PlaybackSession.Position = TimeSpan.Zero;
            player.Play();
        }
        UpdateVideoBar();
    }

    private void VideoPlay_Click(object sender, RoutedEventArgs e) => TogglePlay();

    private void VideoFullScreen_Click(object sender, RoutedEventArgs e) => SetVideoFullScreen(!_videoFullScreen);

    private void VideoMute_Click(object sender, RoutedEventArgs e)
    {
        if (VideoPlayer.MediaPlayer is not { } player) return;
        player.IsMuted = !player.IsMuted;
        if (!player.IsMuted && VideoVolume.Value == 0) VideoVolume.Value = 50;
        UpdateVideoBar();
    }

    private void VideoSeek_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_videoSeeking || VideoPlayer.MediaPlayer is not { } player) return;
        player.PlaybackSession.Position = TimeSpan.FromSeconds(e.NewValue);
    }

    private void VideoVolume_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (VideoPlayer?.MediaPlayer is not { } player) return;
        player.Volume = e.NewValue / 100;
        if (e.NewValue > 0) player.IsMuted = false;
        UpdateVideoBar();
    }

    // ───── Clicks and keys ─────

    /// <summary>A click on the dimmed area closes; on the video it plays/pauses; the bar keeps its own.</summary>
    private void VideoViewer_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (!_videoFullScreen) CloseVideo();
    }

    private void VideoFrame_Tapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (!_videoIsGif) TogglePlay();
    }

    private void VideoFrame_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (_videoIsGif) return;
        TogglePlay();   // undo the first click's play/pause
        SetVideoFullScreen(!_videoFullScreen);
    }

    private void VideoBar_Tapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;

    private void VideoClose_Click(object sender, RoutedEventArgs e) => CloseVideo();

    /// <summary>Esc leaves full screen first, then closes.</summary>
    private void VideoClose_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        e.Handled = true;
        if (_videoFullScreen) SetVideoFullScreen(false);
        else CloseVideo();
    }

    private void VideoPlayPause_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (VideoViewer.Visibility != Visibility.Visible || _videoIsGif) return;
        e.Handled = true;
        TogglePlay();
    }

    private void VideoFullScreen_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (VideoViewer.Visibility != Visibility.Visible || _videoIsGif) return;
        e.Handled = true;
        SetVideoFullScreen(!_videoFullScreen);
    }
}
