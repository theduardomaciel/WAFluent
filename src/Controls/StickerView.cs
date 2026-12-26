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

    private readonly Image _image = new() { Stretch = Stretch.Uniform };

    public StickerView()
    {
        Children.Add(_image);
        Unloaded += (_, _) => AnimatedWebp.Detach(_image);
        // A row can leave the list and come back (recycling, a re-template): when it does, it
        // asks for its animation again rather than keeping the still it was left with.
        Loaded += (_, _) => { if (Source is { } again) _ = AnimatedWebp.AttachAsync(_image, again); };
    }

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((StickerView)d).Load(e.NewValue as string);

    private void Load(string? path)
    {
        AnimatedWebp.Detach(_image);
        _image.Source = path is null ? null : new BitmapImage(new Uri(path)) { DecodePixelWidth = 320 };
        if (path is not null && !AnimatedWebp.IsPlaying(_image)) _ = AnimatedWebp.AttachAsync(_image, path);
    }
}
