using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using WhatsAppNative.Helpers;
using WhatsAppNative.Services;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace WhatsAppNative.Controls;

/// <summary>
/// A sticker in a chat: its first frame at once, then its animation when the file holds one
/// (see <see cref="AnimatedWebp"/>), which stops when the row is recycled or scrolled away.
/// A grid of them (the sticker panel) shows the still: that's a picker, not the conversation.
/// </summary>
public sealed class StickerView : Grid
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(string), typeof(StickerView), new PropertyMetadata(null, OnSourceChanged));

    /// <summary>The sticker's file; null while it is still downloading.</summary>
    public string? Source
    {
        get => (string?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public static readonly DependencyProperty LottieProperty = DependencyProperty.Register(
        nameof(Lottie), typeof(bool), typeof(StickerView), new PropertyMetadata(false, OnLottieChanged));

    /// <summary>A TGS file: show its format honestly instead of sending it to the WebP decoder.</summary>
    public bool Lottie
    {
        get => (bool)GetValue(LottieProperty);
        set => SetValue(LottieProperty, value);
    }

    /// <summary>Only the sticker under the pointer moves (Settings › Customization).</summary>
    public static bool AnimateOnHover { get; set; }

    public static readonly DependencyProperty AudioProperty = DependencyProperty.Register(
        nameof(Audio), typeof(bool), typeof(StickerView), new PropertyMetadata(false, OnAudioChanged));

    /// <summary>
    /// The phone sent this sticker with sound. WhatsApp's own client puts a mute button on those,
    /// in the corner, the same shade as the button that opens the panel — this is the same mark:
    /// the sound never plays here yet, so the button says how the sticker arrived, not that this
    /// one is louder than the others.
    /// </summary>
    public bool Audio
    {
        get => (bool)GetValue(AudioProperty);
        set => SetValue(AudioProperty, value);
    }

    public static readonly DependencyProperty AudioMissingProperty = DependencyProperty.Register(
        nameof(AudioMissing), typeof(bool), typeof(StickerView), new PropertyMetadata(false, OnAudioMissingChanged));

    /// <summary>
    /// The phone sent this sticker with a track and this PC has no copy of it to play: a message
    /// stored before the track was read out of it carries the mark with no file behind it. The
    /// corner then wears a warning, and pressing it says why — a silence that reads as this app's
    /// doing rather than as a sticker that was sent without sound.
    /// </summary>
    public bool AudioMissing
    {
        get => (bool)GetValue(AudioMissingProperty);
        set => SetValue(AudioMissingProperty, value);
    }

    public static readonly DependencyProperty AudioSourceProperty = DependencyProperty.Register(
        nameof(AudioSource), typeof(string), typeof(StickerView), new PropertyMetadata(null, OnAudioSourceChanged));

    /// <summary>The track that came with this sticker, once it is on disk: null until then.</summary>
    public string? AudioSource
    {
        get => (string?)GetValue(AudioSourceProperty);
        set => SetValue(AudioSourceProperty, value);
    }

    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly Border _lottie = new()
    {
        Width = 52,
        Height = 52,
        CornerRadius = new CornerRadius(8),
        Background = Themed.Brush("SubtleFillColorSecondaryBrush"),
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Visibility = Visibility.Collapsed,
        Child = new TextBlock
        {
            Text = "TGS",
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Themed.Brush("TextFillColorSecondaryBrush"),
        },
    };

    /// <summary>
    /// The mute button WhatsApp puts on a sticker with sound: round, in the corner, over a shade
    /// that keeps it readable whatever the sticker shows. Pressing it silences the track and
    /// pressing it again plays it, which is what it says it does.
    /// </summary>
    private readonly Button _sound = new()
    {
        Width = 28,
        Height = 28,
        Padding = new Thickness(0),
        CornerRadius = new CornerRadius(14),
        Background = SoundFace,
        BorderThickness = new Thickness(0),
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top,
        Margin = new Thickness(6, 6, 2, 2),
        Visibility = Visibility.Collapsed,
        Content = new FontIcon
        {
            Glyph = Glyphs.Mute,
            FontFamily = new FontFamily("Segoe Fluent Icons"),
            FontSize = 14,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
        },
    };
    /// <summary>
    /// The button's own shades: on hover it keeps its surface and only deepens a little, because
    /// Button's default hover wash made it all but disappear over the sticker.
    /// </summary>
    private static readonly SolidColorBrush SoundFace = new(Windows.UI.Color.FromArgb(0xB3, 0, 0, 0));
    private static readonly SolidColorBrush SoundHover = new(Windows.UI.Color.FromArgb(0xCC, 0, 0, 0));
    private static readonly SolidColorBrush SoundPressed = new(Windows.UI.Color.FromArgb(0xE6, 0, 0, 0));

    private MediaPlayer? _player;
    private bool _muted = true;
    /// <summary>No track to play at all (see <see cref="AudioMissing"/>): the mark is a warning.</summary>
    private bool _missing;
    private bool _decoding;
    /// <summary>
    /// The one sticker allowed to be heard at a time. A chat is a row of stickers with sound and
    /// playing all of them together is noise, so unmuting one silences whichever was speaking —
    /// the button on that one goes back to the mute mark, which is what happened to it.
    /// </summary>
    private static WeakReference<StickerView>? _sounding;

    private bool _onScreen = true;
    private bool _hovered;

    public StickerView()
    {
        Children.Add(_image);
        Children.Add(_lottie);
        Children.Add(_sound);
        _sound.Resources["ButtonBackgroundPointerOver"] = SoundHover;
        _sound.Resources["ButtonBackgroundPressed"] = SoundPressed;
        _sound.Resources["ButtonBorderBrushPointerOver"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _sound.Resources["ButtonBorderBrushPressed"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        // A warning is not a switch: there is nothing here to silence, and nothing to play.
        _sound.Click += (_, _) => { if (!_missing) Mute(!_muted); };
        // The bubble behind opens the viewer on a tap and can start a drag: neither is meant for
        // the button, so the press ends here.
        _sound.Tapped += (_, e) => e.Handled = true;
        _sound.DoubleTapped += (_, e) => e.Handled = true;
        _sound.PointerPressed += (_, e) => e.Handled = true;
        Unloaded += (_, _) => { AnimatedWebp.Presented -= Follow; AnimatedWebp.Detach(_image); StopSound(); };
        // A row can leave the list and come back (recycling, a re-template): when it does, it
        // asks for its animation again rather than keeping the still it was left with.
        Loaded += (_, _) => { Play(); AnimatedWebp.Presented -= Follow; AnimatedWebp.Presented += Follow; };
        // Scrolling one out of sight stops it and gives its place to a sticker still being looked
        // at: what counts as visible is the part of it inside the scroller's viewport, which the
        // window's height decides, not this element's own IsLoaded (which stays true once built).
        EffectiveViewportChanged += (_, e) => OnScreen(e.EffectiveViewport.Width > 0 && e.EffectiveViewport.Height > 0);
        PointerEntered += (_, _) => { _hovered = true; if (AnimateOnHover) Play(); };
        PointerExited += (_, _) =>
        {
            _hovered = false;
            if (AnimateOnHover) AnimatedWebp.Detach(_image);
        };
    }

    private void OnScreen(bool onScreen)
    {
        if (_onScreen == onScreen) return;
        _onScreen = onScreen;
        if (onScreen) Play();
        else
        {
            AnimatedWebp.Detach(_image);
            StopSound();
        }
    }

    /// <summary>Starts it, when it is somewhere the eye can be: on screen, and if asked, under the pointer.</summary>
    private void Play()
    {
        if (!_onScreen) return;
        if (AnimateOnHover && !_hovered) return;
        // TGS has no visual renderer in this build, but its separate audio track is still playable.
        if (!Lottie && Source is { Length: > 0 } path && !AnimatedWebp.IsPlaying(_image))
            _ = AnimatedWebp.AttachAsync(_image, path);
        PlaySound();
    }

    /// <summary>
    /// Starts the track the sticker came with, unless it was silenced. It plays while the sticker
    /// is on screen, as WhatsApp's does, and the button says which of the two it is doing.
    /// </summary>
    private void PlaySound()
    {
        if (_muted || AudioSource is not { Length: > 0 } file || !_onScreen) return;
        Sole();
        if (_player is null)
        {
            // Looping: a track shorter than the animation rides it round.
            _player = new MediaPlayer { IsLoopingEnabled = true };
            // A sound that won't open leaves a log line instead of a button that does nothing.
            _player.MediaFailed += (_, e) => AppLog.Write($"A sticker's sound would not play: {file} ({e.Error} {e.ExtendedErrorCode})");
        }
        if (_player.Source is not null)
        {
            _player.Play();
            return;
        }
        // Windows on this PC has no Ogg/Opus decoder at all (a WAV opens, this doesn't), so the
        // track is decoded to WAV first — the same way a voice note from the phone is played.
        if (VoiceRecorder.DecodedCopy(file) is { } wav)
        {
            Start(wav);
            return;
        }
        if (_decoding) return;
        _decoding = true;
        var ui = DispatcherQueue.GetForCurrentThread();
        _ = Task.Run(() => VoiceRecorder.DecodeToWav(file)).ContinueWith(task =>
        {
            var decoded = task.Status == TaskStatus.RanToCompletion ? task.Result : null;
            ui?.TryEnqueue(() =>
            {
                _decoding = false;
                if (decoded is null)
                {
                    AppLog.Write($"A sticker's sound would not decode: {file}");
                    return;
                }
                if (_muted || AudioSource != file) return;   // silenced or gone while it decoded
                Start(decoded);
            });
        });
    }

    private void Start(string source)
    {
        if (_player is null) return;
        _player.Source = MediaSource.CreateFromUri(new Uri(source));
        _player.Play();
    }

    /// <summary>
    /// Keeps the sound on the frame it belongs to: a sticker's track is timed to its animation,
    /// so it starts with the frames, repeats with the loop, and is nudged back when the two have
    /// drifted. A track longer than the loop is cut where the loop ends.
    /// </summary>
    private void Follow(Image image)
    {
        if (!ReferenceEquals(image, _image) || _muted || _player is not { } player) return;
        if (!AnimatedWebp.TryGetFrame(_image, out var position, out var period)) return;
        var session = player.PlaybackSession;
        if (session.PlaybackState is not (MediaPlaybackState.Playing or MediaPlaybackState.Buffering))
        {
            player.Play();   // the frames are running again: so is the sound
            return;
        }
        var at = position;
        var length = session.NaturalDuration;
        if (length > TimeSpan.Zero && length < period) at = TimeSpan.FromTicks(position.Ticks % length.Ticks);
        if ((session.Position - at).Duration() > TimeSpan.FromMilliseconds(120)) session.Position = at;
    }

    private void StopSound()
    {
        _player?.Pause();
        _player?.Source = null;
        if (_sounding is { } previous && previous.TryGetTarget(out var other) && ReferenceEquals(other, this)) _sounding = null;
    }

    /// <summary>Silences the sticker or lets it be heard again, whichever the button now says.</summary>
    private void Mute(bool muted)
    {
        _muted = muted;
        Silence(muted);
        // Letting it be heard again starts the sticker over: the track always opens at its own
        // beginning, so the frames go back to theirs instead of meeting it half way round the
        // loop, which is what the phone does when you turn the sound back on.
        if (!muted) Restart();
    }

    /// <summary>Plays the sticker from its first frame again, and with it the track it came with.</summary>
    private void Restart()
    {
        AnimatedWebp.Detach(_image);
        Play();
    }

    /// <summary>Sets the button to match, and stops the track when it is now the silent one.</summary>
    private void Silence(bool silent)
    {
        ShowMark(silent);
        if (silent) StopSound();
    }

    /// <summary>
    /// The corner's mark: the warning while there is no track to play at all, otherwise the mute
    /// or the speaker, whichever the sound is now doing.
    /// </summary>
    private void ShowMark(bool silent)
    {
        if ((_sound.Content as FontIcon) is { } icon)
            icon.Glyph = _missing ? Glyphs.Warning : silent ? Glyphs.Mute : Glyphs.Volume;
    }

    /// <summary>
    /// Turns the button into a warning that says why it does nothing, or back into the switch it
    /// was: the words live on the button itself, since a sticker has no room for anything else.
    /// </summary>
    private void Missing(bool missing)
    {
        _missing = missing;
        ShowMark(_muted);
        ToolTipService.SetToolTip(_sound, missing ? Loc.T("text.thisStickersSoundIsntOnThisPc") : null);
    }

    /// <summary>Takes the sound from whichever sticker had it, if that isn't this one.</summary>
    private void Sole()
    {
        if (_sounding is { } previous && previous.TryGetTarget(out var other) && !ReferenceEquals(other, this))
        {
            other._muted = true;
            other.Silence(silent: true);
        }
        _sounding = new WeakReference<StickerView>(this);
    }

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((StickerView)d).Load(e.NewValue as string);

    private static void OnLottieChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((StickerView)d).Load(((StickerView)d).Source);

    private static void OnAudioChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((StickerView)d)._sound.Visibility = e.NewValue is true ? Visibility.Visible : Visibility.Collapsed;

    private static void OnAudioMissingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((StickerView)d).Missing(e.NewValue is true);

    private static void OnAudioSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((StickerView)d).PlaySound();

    private void Load(string? path)
    {
        AnimatedWebp.Detach(_image);
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        _lottie.Visibility = Lottie ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(this, Lottie ? Loc.T("text.lottieStickerNotSupported") : null);
        if (Lottie)
        {
            _image.Source = null;
            LoadTimed?.Invoke(0, System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds);
            return;
        }
        var file = !string.IsNullOrEmpty(path) && File.Exists(path);
        var existsMs = System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds;
        // Nothing yet, however the emptiness arrives: a message with no file binding an empty
        // string once went straight into new Uri() and took the window down.
        _image.Source = file ? new BitmapImage(new Uri(path!)) { DecodePixelWidth = 320 } : null;
        LoadTimed?.Invoke(existsMs, System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds - existsMs);
        Play();
    }

    /// <summary>Set by the self-test: a still's load, with the stat and the bitmap it made (ms, ms).</summary>
    internal static Action<double, double>? LoadTimed;
}
