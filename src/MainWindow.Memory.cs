using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WhatsAppNative.Controls;
using WhatsAppNative.Models;

namespace WhatsAppNative;

/// <summary>
/// Pictures let go of when they scroll away. The conversation keeps the rows it has taken
/// off screen to reuse them, and each would otherwise hold its decoded photo, sticker or
/// preview until it's reused; now those are dropped as the row is put aside and decoded
/// again (from disk, quickly) when it comes back.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>Rows put aside with their pictures dropped, and the message each showed.</summary>
    private readonly ConditionalWeakTable<UIElement, Message> _released = new();

    private void SetupMemory()
    {
        Messages.ElementClearing += (_, e) =>
        {
            // The message is on the row's Tag, not its DataContext: by the time the repeater
            // clears an element it has already taken the DataContext back, so a DataContext
            // pattern here never matches and nothing is ever released (the self-test's native
            // tally showed the event firing over a thousand times with zero releases).
            if (e.Element is not FrameworkElement { Tag: Message m } row) return;
            Helpers.NativeAudit.Hit("memory.release");
            // A message with no picture of any kind has nothing for the walk below to let go of,
            // and its row would be re-bound on its way back in for nothing — text rows are most
            // of a chat, and the self-test showed thousands of clears a run finding no image.
            if (!m.HasMediaFile && !m.HasThumb && m.ReplyThumb is null && !m.HasLink) return;
            if (Release(row)) _released.AddOrUpdate(row, m);
        };
        Messages.ElementPrepared += (_, e) =>
        {
            if (!_released.TryGetValue(e.Element, out var before)) return;
            _released.Remove(e.Element);
            if (e.Element is not FrameworkElement { Tag: Message } row) return;
            // Back for another message: its bindings already drew it. Back for the same one:
            // the bindings don't run again by themselves, so they're asked to — the children
            // bind to the DataContext, so that is what gets poked, not the Tag.
            if (ReferenceEquals(row.Tag, before))
            {
                row.DataContext = null;
                row.DataContext = before;
            }
            Restore(row);
        };
    }

    /// <summary>Drops the pictures in the row's tree; true when there was one to drop.</summary>
    private static bool Release(DependencyObject parent)
    {
        var cleared = false;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            switch (VisualTreeHelper.GetChild(parent, i))
            {
                case AlbumGrid album:
                    album.Release();
                    cleared = true;
                    continue;
                case MapView or GifPlayer or QuoteBlock:
                    continue;   // they look after their own
                case Image image:
                    image.Source = null;
                    cleared = true;
                    continue;
                case Border { Background: ImageBrush brush } border:
                    brush.ImageSource = null;
                    cleared = true;
                    cleared |= Release(border);
                    continue;
                case Panel { Background: ImageBrush brush } panel:
                    brush.ImageSource = null;
                    cleared = true;
                    cleared |= Release(panel);
                    continue;
                case var child:
                    cleared |= Release(child);
                    continue;
            }
        }
        return cleared;
    }

    private static void Restore(DependencyObject parent)
    {
        Helpers.NativeAudit.Hit("memory.restore");
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is AlbumGrid album) album.Restore();
            else Restore(child);
        }
    }
}
