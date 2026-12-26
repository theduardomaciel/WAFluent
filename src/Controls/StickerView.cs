using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WhatsAppNative.Helpers;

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

    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private bool _onScreen = true;
    private bool _hovered;

    public StickerView()
    {
        Children.Add(_image);
        Unloaded += (_, _) => AnimatedWebp.Detach(_image);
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
        else AnimatedWebp.Detach(_image);
    }

    /// <summary>Starts it, when it is somewhere the eye can be: on screen, and if asked, under the pointer.</summary>
    private void Play()
    {
        if (Source is not { Length: > 0 } path || !_onScreen) return;
        if (AnimateOnHover && !_hovered) return;
        if (!AnimatedWebp.IsPlaying(_image)) _ = AnimatedWebp.AttachAsync(_image, path);
    }

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((StickerView)d).Load(e.NewValue as string);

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
