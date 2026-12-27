using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WhatsAppNative.Helpers;
using WhatsAppNative.Services;

namespace WhatsAppNative.Controls;

/// <summary>
/// The sticker button's panel, like WhatsApp's: the stickers you starred and the ones you sent,
/// in grids, with a GIF | Stickers switch at the bottom (emoji have their own keyboard).
/// Favourites are the ones starred on your phone (synced); Recents are the stickers you sent,
/// newest first, as WhatsApp's are — what other people send stays in their chats. Click one to
/// send it. The GIF side is GIPHY's trending and search, fetched when it is first shown, so a
/// chat's GIFs cost this panel nothing.
/// </summary>
public sealed partial class StickerPanel : Grid
{
    private const double Cell = 92;
    private const int Columns = 4;
    /// <summary>Room beside the grid: the panel is the grid and this much on each side.</summary>
    private const double Gutter = 8;
    /// <summary>Titles line up with the first tile: the gutter plus the tile's 3 px margin.</summary>
    private const double Inset = Gutter + 3;

    /// <summary>A sticker was picked (sent by the window, then the panel closes).</summary>
    public event Action<StickerDto>? Picked;

    /// <summary>A GIF from search was picked (the window downloads and sends it).</summary>
    public event Action<Giphy.Gif>? GifPicked;

    /// <summary>The GIPHY key; empty (a build without one): no search.</summary>
    public string GiphyKey { get; set; } = "";

    /// <summary>Asks for a sticker's file (it arrives through <see cref="MediaArrived"/>).</summary>
    public event Action<StickerDto>? DownloadWanted;

    private readonly StackPanel _sections = new() { Padding = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _empty = new()
    {
        TextWrapping = TextWrapping.Wrap,
        TextAlignment = TextAlignment.Center,
        Margin = new Thickness(40, 60, 40, 0),
        Visibility = Visibility.Collapsed,
    };
    private readonly Button _gifTab, _stickerTab;
    private readonly Dictionary<(string, string), Grid> _cells = new();
    private readonly HashSet<(string, string)> _failed = new();
    private IReadOnlyList<StickerDto> _favorites = [], _stickers = [];
    private bool _showGifs;

    private readonly TextBox _search = new()
    {
        PlaceholderText = Loc.T("text.searchGiphy"),
        Margin = new Thickness(Gutter, 12, Gutter, 2),
        Visibility = Visibility.Collapsed,
    };
    private readonly ScrollViewer _scroller = new();
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private CancellationTokenSource? _searching;
    private string? _loadedQuery, _loadedKey;
    private IReadOnlyList<Giphy.Gif>? _results;
    private string? _searchError;

    public StickerPanel()
    {
        Width = Columns * Cell + Gutter * 2;
        Height = 440;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _empty.Foreground = Themed.Brush("TextFillColorSecondaryBrush");
        Children.Add(_search);
        _scroller.Content = new Grid { Children = { _sections, _empty } };
        SetRow(_scroller, 1);
        Children.Add(_scroller);
        _search.TextChanged += (_, _) => { _debounce.Stop(); _debounce.Start(); };
        _debounce.Tick += (_, _) => { _debounce.Stop(); if (_showGifs) Show(gifs: true); };

        // GIF | Stickers, a quiet pill at the bottom.
        _gifTab = Tab("GIF", null);
        _stickerTab = Tab(null, StickerGlyph());
        _gifTab.Click += (_, _) => Show(gifs: true);
        _stickerTab.Click += (_, _) => Show(gifs: false);
        var pill = new Border
        {
            CornerRadius = new CornerRadius(18),
            BorderThickness = new Thickness(1),
            BorderBrush = Themed.Brush("CardStrokeColorDefaultBrush"),
            Background = Themed.Brush("CardBackgroundFillColorDefaultBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 10),
            Padding = new Thickness(3),
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Children = { _gifTab, _stickerTab } },
        };
        SetRow(pill, 2);
        Children.Add(pill);
    }

    /// <summary>New contents from the core; shows the stickers first.</summary>
    public void SetItems(IReadOnlyList<StickerDto> favorites, IReadOnlyList<StickerDto> stickers)
    {
        _favorites = favorites;
        _stickers = stickers;
        Show(_showGifs);
    }

    /// <summary>Switches to the GIF or sticker side.</summary>
    public void ShowTab(bool gifs) => Show(gifs);

    /// <summary>A sticker's file finished downloading.</summary>
    public void MediaArrived(string chatId, string messageId, string path)
    {
        _failed.Remove((chatId, messageId));
        if (!_cells.Remove((chatId, messageId), out var cell)) return;
        cell.Children.Clear();
        cell.Children.Add(new Image { Source = new BitmapImage(new Uri(path)) { DecodePixelWidth = 180 }, Stretch = Stretch.Uniform });
    }

    /// <summary>A sticker's file couldn't be fetched (expired on the server).</summary>
    public void MediaFailed(string chatId, string messageId)
    {
        _failed.Add((chatId, messageId));
        if (!_cells.Remove((chatId, messageId), out var cell)) return;
        cell.Children.Clear();
        var glyph = StickerGlyph(22);
        glyph.Opacity = 0.35;
        cell.Children.Add(glyph);
        ToolTipService.SetToolTip(cell, Loc.T("text.couldntLoadThisSticker"));
    }

    private void Show(bool gifs)
    {
        var scrollTop = gifs != _showGifs || _search.Text.Trim() != _loadedQuery;
        _showGifs = gifs;
        Highlight(_gifTab, gifs);
        Highlight(_stickerTab, !gifs);
        _sections.Children.Clear();
        _cells.Clear();
        var searchable = GiphyKey.Length > 0;
        _search.Visibility = gifs && searchable ? Visibility.Visible : Visibility.Collapsed;
        var query = _search.Text.Trim();
        var empty = false;
        if (gifs)
        {
            if (searchable)
            {
                if (query != _loadedQuery || GiphyKey != _loadedKey) _ = SearchAsync(query);
                Results(query.Length == 0 ? Loc.T("text.trending") : Loc.T("text.gifsFor", query));
            }
            else
            {
                empty = true;
            }
        }
        else
        {
            Section(Loc.T("text.favourites"), _favorites);
            Section(Loc.T("text.recentStickers"), _stickers);
            empty = _favorites.Count + _stickers.Count == 0;
        }
        _empty.Text = gifs
            ? Loc.T("text.gifSearchIsntSetUp")
            : Loc.T("text.stickersYouStarOnYour");
        _empty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (scrollTop) _scroller.ChangeView(null, 0, null, disableAnimation: true);
    }

    // â”€â”€â”€â”€â”€ GIF search â”€â”€â”€â”€â”€

    private async Task SearchAsync(string query)
    {
        _searching?.Cancel();
        var cancel = (_searching = new CancellationTokenSource()).Token;
        _loadedQuery = query;
        _loadedKey = GiphyKey;
        _results = null;
        _searchError = null;
        try
        {
            var results = await Giphy.SearchAsync(GiphyKey, query, cancel);
            if (cancel.IsCancellationRequested) return;
            _results = results;
        }
        catch (Giphy.KeyRefusedException e)
        {
            _searchError = e.Message;
        }
        catch (Exception) when (!cancel.IsCancellationRequested)
        {
            _searchError = Loc.T("text.gifSearchIsntReachableRightNow");
        }
        catch (Exception)
        {
            return;   // replaced by a newer search
        }
        if (_showGifs) Show(gifs: true);
    }

    /// <summary>Search results (or trending) with GIPHY's attribution.</summary>
    private void Results(string title)
    {
        var header = new Grid { Margin = new Thickness(Inset, 10, Inset, 6) };
        header.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 110, 0) });
        header.Children.Add(new TextBlock
        {
            Text = "Powered by GIPHY",
            FontSize = 11,
            Foreground = Themed.Brush("TextFillColorSecondaryBrush"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        });
        _sections.Children.Add(header);
        if (_searchError is { } error)
        {
            Hint(error);
            return;
        }
        if (_results is null)
        {
            _sections.Children.Add(Skeleton());
            return;
        }
        if (_results.Count == 0)
        {
            Hint(Loc.T("text.noGifsFound"));
            return;
        }
        var grid = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = Cell, ItemHeight = Cell, Width = Columns * Cell, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 4) };
        foreach (var gif in _results) grid.Children.Add(ResultButton(gif));
        _sections.Children.Add(grid);
    }

    private Button ResultButton(Giphy.Gif gif)
    {
        var button = new Button
        {
            Content = new Border
            {
                Width = Cell - 12,
                Height = Cell - 12,
                CornerRadius = new CornerRadius(8),
                Background = Themed.Brush("FileCardBrush"),
                Child = new Image { Source = new BitmapImage(new Uri(gif.Preview)) { DecodePixelWidth = 180 }, Stretch = Stretch.UniformToFill },
            },
            Padding = new Thickness(0),
            Margin = new Thickness(3),
            Width = Cell - 6,
            Height = Cell - 6,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        };
        ToolTipService.SetToolTip(button, string.IsNullOrWhiteSpace(gif.Title) ? Loc.T("text.sendGif") : gif.Title);
        button.Click += (_, _) => GifPicked?.Invoke(gif);
        return button;
    }

    /// <summary>The room GIPHY's first answer will fill, while it is being asked.</summary>
    private static VariableSizedWrapGrid Skeleton()
    {
        var grid = new VariableSizedWrapGrid
        {
            Orientation = Orientation.Horizontal,
            ItemWidth = Cell,
            ItemHeight = Cell,
            Width = Columns * Cell,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 4),
        };
        var tile = Themed.Brush("SubtleFillColorSecondaryBrush");
        for (var i = 0; i < Columns * 2; i++)
        {
            grid.Children.Add(new Border
            {
                Width = Cell - 6,
                Height = Cell - 6,
                Margin = new Thickness(3),
                CornerRadius = new CornerRadius(10),
                Background = tile,
            });
        }
        return grid;
    }

    private void Hint(string text) => _sections.Children.Add(new TextBlock
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        FontSize = 13,
        Foreground = Themed.Brush("TextFillColorSecondaryBrush"),
        Margin = new Thickness(Inset, 8, Inset, 8),
    });

    /// <summary>A titled grid; nothing when there are no items.</summary>
    private void Section(string title, IReadOnlyList<StickerDto> items)
    {
        if (items.Count == 0) return;
        _sections.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Margin = new Thickness(Inset, 10, Inset, 6),
        });
        var grid = new VariableSizedWrapGrid
        {
            Orientation = Orientation.Horizontal,
            ItemWidth = Cell,
            ItemHeight = Cell,
            Width = Columns * Cell,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 4),
        };
        foreach (var item in items) grid.Children.Add(ItemButton(item));
        _sections.Children.Add(grid);
    }

    private Button ItemButton(StickerDto item)
    {
        var cell = new Grid { Width = Cell - 12, Height = Cell - 12 };
        Image? picture = null;
        if (item.Path is { Length: > 0 } path && File.Exists(path))
        {
            _failed.Remove((item.ChatId, item.MessageId));
            picture = new Image { Source = new BitmapImage(new Uri(path)) { DecodePixelWidth = 180 }, Stretch = Stretch.Uniform };
            cell.Children.Add(picture);
        }
        else if (_failed.Contains((item.ChatId, item.MessageId)))
        {
            // Already failed this session: show the glyph instead of asking again on every rebuild.
            var glyph = StickerGlyph(22);
            glyph.Opacity = 0.35;
            cell.Children.Add(glyph);
            ToolTipService.SetToolTip(cell, Loc.T("text.couldntLoadThisSticker"));
            _cells[(item.ChatId, item.MessageId)] = cell;
        }
        else
        {
            cell.Children.Add(new ProgressRing { Width = 22, Height = 22, IsActive = true });
            _cells[(item.ChatId, item.MessageId)] = cell;
            DownloadWanted?.Invoke(item);
        }

        var button = new Button
        {
            Content = cell,
            Padding = new Thickness(0),
            Margin = new Thickness(3),
            Width = Cell - 6,
            Height = Cell - 6,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        };
        // An animated sticker plays while the pointer is on it: the grid is a picker, and a wall
        // of a hundred animations isn't worth the window's time.
        if (picture is not null && item.Path is { } animated && AnimatedWebp.LooksAnimated(animated))
        {
            button.PointerEntered += (_, _) => { if (!AnimatedWebp.IsPlaying(picture)) _ = AnimatedWebp.AttachAsync(picture, animated); };
            button.PointerExited += (_, _) => AnimatedWebp.Detach(picture);
        }
        ToolTipService.SetToolTip(button, Loc.T("text.sendSticker"));
        button.Click += (_, _) => Picked?.Invoke(item);
        return button;
    }

    private static Button Tab(string? text, UIElement? icon) => new()
    {
        Content = icon ?? new TextBlock { Text = text, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
        Width = 84,
        Height = 30,
        Padding = new Thickness(0),
        CornerRadius = new CornerRadius(15),
        BorderThickness = new Thickness(0),
    };

    private static void Highlight(Button tab, bool on) =>
        tab.Background = on ? Themed.Brush("SubtleFillColorSecondaryBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    /// <summary>A sticker: a rounded square with its corner peeled.</summary>
    /// <param name="host">
    /// The control the glyph is drawn in, when there is one: its Foreground is then the glyph's
    /// colour, exactly as it is for the FontIcons beside it (pointer-over included), instead of a
    /// brush looked up by hand, which answered for Windows' theme rather than the window's.
    /// </param>
    public static UIElement StickerGlyph(double size = 16, Control? host = null)
    {
        var glyph = StickerPath(size);
        if (host is not null)
        {
            BindingOperations.SetBinding(glyph, Microsoft.UI.Xaml.Shapes.Path.StrokeProperty,
                new Binding { Path = new PropertyPath("Foreground"), Source = host });
            return glyph;
        }
        // Re-colour once shown and on theme changes: created before the light theme applies.
        glyph.Loaded += (_, _) => glyph.Stroke = Themed.Brush("TextFillColorPrimaryBrush");
        glyph.ActualThemeChanged += (_, _) => glyph.Stroke = Themed.Brush("TextFillColorPrimaryBrush");
        return glyph;
    }

    private static Microsoft.UI.Xaml.Shapes.Path StickerPath(double size) => new Microsoft.UI.Xaml.Shapes.Path
    {
        Data = (Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(typeof(Geometry),
            "M4.5,0.7 H12.5 A3.8,3.8 0 0 1 16.3,4.5 V10.2 L10.2,16.3 H4.5 A3.8,3.8 0 0 1 0.7,12.5 V4.5 A3.8,3.8 0 0 1 4.5,0.7 Z M10.2,16.3 V13 A2.8,2.8 0 0 1 13,10.2 H16.3"),
        Stroke = Themed.Brush("TextFillColorPrimaryBrush"),
        StrokeThickness = 1.3,
        StrokeLineJoin = PenLineJoin.Round,
        Width = size + 1,
        Height = size + 1,
        Stretch = Stretch.Uniform,
    };
}
