using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WhatsAppNative.Helpers;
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

    public static readonly DependencyProperty AudioSourceProperty = DependencyProperty.Register(
        nameof(AudioSource), typeof(string), typeof(StickerView), new PropertyMetadata(null, OnAudioSourceChanged));

    /// <summary>The track that came with this sticker, once it is on disk: null until then.</summary>
    public string? AudioSource
    {
        get => (string?)GetValue(AudioSourceProperty);
        set => SetValue(AudioSourceProperty, value);
    }

    private readonly Image _image = new() { Stretch = Stretch.Uniform };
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
        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xB3, 0, 0, 0)),
        BorderThickness = new Thickness(0),
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top,
        Margin = new Thickness(2),
        Visibility = Visibility.Collapsed,
        Content = new FontIcon
        {
            Glyph = Glyphs.Mute,
            FontFamily = new FontFamily("Segoe Fluent Icons"),
            FontSize = 14,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
        },
    };
    private MediaPlayer? _player;
    private bool _muted = true;

    private bool _onScreen = true;
    private bool _hovered;

    public StickerView()
    {
        Children.Add(_image);
        Children.Add(_sound);
        _sound.Click += (_, _) => Mute(!_muted);
        Unloaded += (_, _) => { AnimatedWebp.Detach(_image); StopSound(); };
        // A row can leave the list and come back (recycling, a re-template): when it does, it
        // asks for its animation again rather than keeping the still it was left with.
        Loaded += (_, _) => Play();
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
        if (Source is not { Length: > 0 } path || !_onScreen) return;
        if (AnimateOnHover && !_hovered) return;
        if (!AnimatedWebp.IsPlaying(_image)) _ = AnimatedWebp.AttachAsync(_image, path);
        PlaySound();
    }

    /// <summary>
    /// Starts the track the sticker came with, unless it was silenced. It plays while the sticker
    /// is on screen, as WhatsApp's does, and the button says which of the two it is doing.
    /// </summary>
    private void PlaySound()
    {
        if (_muted || AudioSource is not { Length: > 0 } file || !_onScreen) return;
        if (_player is { } running)
        {
            // Returning to a row that never went away: carry on rather than start over.
            if (running.Source is not null && running.CurrentState != MediaPlayerState.Paused) return;
        }
        _player ??= new MediaPlayer();
        _player.Source = MediaSource.CreateFromUri(new Uri(file));
        _player.Play();
    }

    private void StopSound()
    {
        _player?.Pause();
        _player?.Source = null;
    }

    /// <summary>Silences the sticker or lets it be heard again, whichever the button now says.</summary>
    private void Mute(bool muted)
    {
        _muted = muted;
        if ((_sound.Content as FontIcon) is { } icon) icon.Glyph = muted ? Glyphs.Mute : Glyphs.Volume;
        if (muted) StopSound();
        else PlaySound();
    }

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((StickerView)d).Load(e.NewValue as string);

    private static void OnAudioChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((StickerView)d)._sound.Visibility = e.NewValue is true ? Visibility.Visible : Visibility.Collapsed;

    private static void OnAudioSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((StickerView)d).PlaySound();

    private void Load(string? path)
    {
        AnimatedWebp.Detach(_image);
        // Nothing yet, however the emptiness arrives: a message with no file binding an empty
        // string once went straight into new Uri() and took the window down.
        _image.Source = string.IsNullOrEmpty(path) || !File.Exists(path)
            ? null
            : new BitmapImage(new Uri(path)) { DecodePixelWidth = 320 };
        Play();
    }
}
