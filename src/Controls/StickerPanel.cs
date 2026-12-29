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
    private enum Mode { Gifs, Stickers, Packs }
    private enum SectionKind { Favorites, Recents, Pack }
    private sealed record PackFailure(string Kind, string Reason, string PackId);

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
    /// <summary>Force another fetch after a failed tile; a failed tile never sends by accident.</summary>
    public event Action<StickerDto>? RetryWanted;
    public event Action<StickerDto, bool>? FavoriteChanging;
    public event Action<StickerDto>? RecentRemoving;
    /// <summary>Pack requests carry the panel's request id so stale responses can be ignored.</summary>
    public event Action<string>? PackListWanted;
    public event Action<string, string>? PackWanted;
    public event Action<string>? DiscoveryWanted;

    private readonly StackPanel _sections = new() { Padding = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _empty = new()
    {
        TextWrapping = TextWrapping.Wrap,
        TextAlignment = TextAlignment.Center,
        Margin = new Thickness(40, 60, 40, 0),
        Visibility = Visibility.Collapsed,
    };
    private readonly Button _gifTab, _stickerTab, _packTab;
    private readonly Dictionary<(string, string), Grid> _cells = new();
    private readonly Dictionary<(string, string), Button> _buttons = new();
    private readonly Dictionary<(string, string), string> _labels = new();
    private readonly Dictionary<(string, string), StickerDto> _known = new();
    private readonly Dictionary<(string, string), string> _failed = new();
    private IReadOnlyList<StickerDto> _favorites = [], _stickers = [];
    private IReadOnlyList<StickerPackDto> _packs = [];
    private StickerPackDto? _openPack;
    private Mode _mode = Mode.Stickers;
    private string _packRequest = "";
    private string _packRequestPackId = "";
    private PackFailure? _packError;
    private string _packListKind = "store";
    private bool _packsRequested;
    private bool _packsLoading;

    private PackFailure? ListError => _packError is { } error
        && error.Kind == _packListKind && (error.Kind is "store" or "discovery") ? error : null;

    private PackFailure? OpenPackError(string packId) => _packError is { Kind: "pack" } error
        && error.PackId == packId ? error : null;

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
        _debounce.Tick += (_, _) => { _debounce.Stop(); if (_mode == Mode.Gifs) Show(Mode.Gifs); };

        // GIF | Stickers | Packs, a quiet pill at the bottom.
        _gifTab = Tab("GIF", null);
        _stickerTab = Tab(null, StickerGlyph());
        _packTab = Tab(Loc.T("text.packs"), null);
        _gifTab.Click += (_, _) => Show(Mode.Gifs);
        _stickerTab.Click += (_, _) => Show(Mode.Stickers);
        _packTab.Click += (_, _) =>
        {
            if (_openPack is null && (!_packsRequested || ListError is not null)) RetryList();
            else Show(Mode.Packs);
        };
        var pill = new Border
        {
            CornerRadius = new CornerRadius(18),
            BorderThickness = new Thickness(1),
            BorderBrush = Themed.Brush("CardStrokeColorDefaultBrush"),
            Background = Themed.Brush("CardBackgroundFillColorDefaultBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 10),
            Padding = new Thickness(3),
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Children = { _gifTab, _stickerTab, _packTab } },
        };
        SetRow(pill, 2);
        Children.Add(pill);
    }

    /// <summary>New contents from the core; shows the stickers first.</summary>
    public void SetItems(IReadOnlyList<StickerDto> favorites, IReadOnlyList<StickerDto> stickers)
    {
        _favorites = favorites;
        _stickers = stickers;
        Show(_mode);
    }

    /// <summary>Switches to the GIF or sticker side.</summary>
    public void ShowTab(bool gifs) => Show(gifs ? Mode.Gifs : Mode.Stickers);

    /// <summary>A sticker's file finished downloading.</summary>
    public void MediaArrived(string chatId, string messageId, string path)
    {
        var key = (chatId, messageId);
        _failed.Remove(key);
        if (_buttons.TryGetValue(key, out var button) && _labels.TryGetValue(key, out var label))
            ToolTipService.SetToolTip(button, label);
        if (!_cells.Remove(key, out var cell)) return;
        cell.Children.Clear();
        ToolTipService.SetToolTip(cell, null);
        _known.TryGetValue(key, out var item);
        if (item is { Lottie: true })
        {
            cell.Children.Add(LottieMark());
            ToolTipService.SetToolTip(cell, Loc.T("text.lottieStickerNotSupported"));
        }
        else
        {
            cell.Children.Add(new Image { Source = new BitmapImage(new Uri(path)) { DecodePixelWidth = 180 }, Stretch = Stretch.Uniform });
        }
        if (item is { HasAudio: true }) cell.Children.Add(AudioBadge());
    }

    /// <summary>A sticker's file couldn't be fetched; the reason stays on the tile and tap retries.</summary>
    public void MediaFailed(string chatId, string messageId, string reason)
    {
        var key = (chatId, messageId);
        _failed[key] = reason;
        if (_buttons.TryGetValue(key, out var button)) ToolTipService.SetToolTip(button, FailureText(reason));
        if (!_cells.Remove(key, out var cell)) return;
        cell.Children.Clear();
        var glyph = StickerGlyph(22);
        glyph.Opacity = 0.35;
        cell.Children.Add(glyph);
        ToolTipService.SetToolTip(cell, FailureText(reason));
        if (_known.TryGetValue(key, out var item) && item.HasAudio) cell.Children.Add(AudioBadge());
    }

    private static string FailureText(string reason) => string.IsNullOrWhiteSpace(reason)
        ? Loc.T("text.couldntLoadThisSticker")
        : $"{Loc.T("text.couldntLoadThisSticker")}\n{reason}";

    /// App-state favorite/recent mutations are indexed by the plaintext SHA-256. A local
    /// `message:` fallback can be sent and retried, but there is no honest server mutation for it.
    private static bool HasWireHash(string id)
    {
        if (id.StartsWith("message:", StringComparison.Ordinal)) return false;
        try
        {
            var base64 = id.Replace('-', '+').Replace('_', '/');
            base64 = (base64.Length % 4) switch
            {
                0 => base64,
                2 => base64 + "==",
                3 => base64 + "=",
                _ => "",
            };
            return base64.Length > 0 && Convert.FromBase64String(base64).Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string PackErrorText(string reason) => $"{Loc.T("text.packsCouldNotLoad")} {reason}";

    private static UIElement LottieMark() => new Border
    {
        Width = 52,
        Height = 52,
        CornerRadius = new CornerRadius(8),
        Background = Themed.Brush("SubtleFillColorSecondaryBrush"),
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

    private static UIElement AudioBadge() => new Border
    {
        Width = 24,
        Height = 24,
        CornerRadius = new CornerRadius(12),
        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xB3, 0, 0, 0)),
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Bottom,
        Margin = new Thickness(0, 0, 3, 3),
        Child = new FontIcon
        {
            Glyph = Glyphs.Volume,
            FontFamily = new FontFamily("Segoe Fluent Icons"),
            FontSize = 11,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
        },
    };

    private void Show(Mode mode)
    {
        var scrollTop = mode != _mode || (mode == Mode.Gifs && _search.Text.Trim() != _loadedQuery);
        _mode = mode;
        Highlight(_gifTab, mode == Mode.Gifs);
        Highlight(_stickerTab, mode == Mode.Stickers);
        Highlight(_packTab, mode == Mode.Packs);
        _sections.Children.Clear();
        _cells.Clear();
        _buttons.Clear();
        _labels.Clear();
        _known.Clear();
        var searchable = GiphyKey.Length > 0;
        _search.Visibility = mode == Mode.Gifs && searchable ? Visibility.Visible : Visibility.Collapsed;
        var query = _search.Text.Trim();
        var empty = false;
        if (mode == Mode.Gifs)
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
            _empty.Text = Loc.T("text.gifSearchIsntSetUp");
        }
        else if (mode == Mode.Stickers)
        {
            Section(Loc.T("text.favourites"), _favorites, SectionKind.Favorites);
            Section(Loc.T("text.recentStickers"), _stickers, SectionKind.Recents);
            empty = _favorites.Count + _stickers.Count == 0;
            _empty.Text = Loc.T("text.stickersYouStarOnYour");
        }
        else
        {
            empty = ShowPacks();
            _empty.Text = ListError is not null ? Loc.T("text.packsCouldNotLoad")
                : _packsLoading ? Loc.T("text.loadingStickerPacks") : Loc.T("text.noStickerPacks");
        }
        _empty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (scrollTop) _scroller.ChangeView(null, 0, null, disableAnimation: true);
    }

    /// <summary>A response owned by the current pack request; cached and fresh answers share its id.</summary>
    public void SetPacks(string requestId, string kind, IReadOnlyList<StickerPackDto> packs, bool cached)
    {
        if (requestId != _packRequest) return;
        if (!cached)
        {
            _packsLoading = false;
            _packError = null;
        }
        if (kind == "pack")
        {
            if (packs.FirstOrDefault() is not { } pack) return;
            var merged = _packs.ToList();
            var at = merged.FindIndex(candidate => candidate.Id == pack.Id);
            if (at >= 0) merged[at] = pack;
            else merged.Add(pack);
            _packs = merged;
            _openPack = pack;
        }
        else if (kind is "store" or "discovery")
        {
            _packs = packs;
            _openPack = null;
        }
        else
        {
            return;
        }
        if (_mode == Mode.Packs) Show(Mode.Packs);
    }

    public void SetPackError(string requestId, string kind, string reason)
    {
        if (requestId != _packRequest) return;
        _packsLoading = false;
        _packError = new PackFailure(kind, reason, _packRequestPackId);
        if (_mode == Mode.Packs) Show(Mode.Packs);
    }

    private string NextPackRequest(string packId = "")
    {
        _packsRequested = true;
        _packsLoading = true;
        _packError = null;
        _packRequestPackId = packId;
        _packRequest = Guid.NewGuid().ToString("N");
        return _packRequest;
    }

    /// Local navigation owns a new generation even when it needs no network request. A response

    /// for the view the user just left must not reopen a pack or replace the current one.
    private void InvalidatePackRequest()
    {
        _packsLoading = false;
        _packRequestPackId = "";
        _packRequest = Guid.NewGuid().ToString("N");
    }

    private void RetryList()
    {
        if (ListError is { Kind: "discovery" }) RequestDiscovery();
        else RequestStore();
    }

    private void RequestStore()
    {
        _openPack = null;
        if (_packListKind != "store") { _packListKind = "store"; _packs = []; }
        var request = NextPackRequest();
        Show(Mode.Packs);
        PackListWanted?.Invoke(request);
    }

    private void RequestDiscovery()
    {
        _openPack = null;
        if (_packListKind != "discovery") { _packListKind = "discovery"; _packs = []; }
        var request = NextPackRequest();
        Show(Mode.Packs);
        DiscoveryWanted?.Invoke(request);
    }

    private void RequestPack(StickerPackDto pack)
    {
        _openPack = pack;
        var request = NextPackRequest(pack.Id);
        Show(Mode.Packs);
        PackWanted?.Invoke(request, pack.Id);
    }

    private void OpenPack(StickerPackDto pack)
    {
        if (pack.Stickers is { Count: > 0 })
        {
            _openPack = pack;
            InvalidatePackRequest();
            Show(Mode.Packs);
        }
        else
        {
            RequestPack(pack);
        }
    }

    /// <summary>Draws the pack list or one open pack and returns whether the generic empty text is needed.</summary>
    private bool ShowPacks()
    {
        if (_openPack is { } open)
        {
            var back = new Button { Content = Loc.T("text.backToPacks"), Margin = new Thickness(Inset, 8, Inset, 0) };
            back.Click += (_, _) => { _openPack = null; InvalidatePackRequest(); Show(Mode.Packs); };
            _sections.Children.Add(back);
            _sections.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(open.Publisher) ? open.Name : $"{open.Name} · {open.Publisher}",
                FontSize = 15,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(Inset, 8, Inset, 6),
            });
            var items = open.Stickers ?? [];
            Section(Loc.T("text.stickers"), items, SectionKind.Pack);
            if (OpenPackError(open.Id) is { } openError) Hint(PackErrorText(openError.Reason));
            else if (items.Count == 0) Hint(Loc.T(_packsLoading ? "text.loadingStickerPacks" : "text.noStickersInPack"));
            return false;
        }

        var discover = new Button { Content = Loc.T("text.discoverStickerPacks"), Margin = new Thickness(Inset, 8, Inset, 4) };
        discover.Click += (_, _) => RequestDiscovery();
        _sections.Children.Add(discover);
        if (_packs.Count > 0)
        {
            var grid = new VariableSizedWrapGrid
            {
                Orientation = Orientation.Horizontal,
                ItemWidth = Cell,
                ItemHeight = Cell + 28,
                Width = Columns * Cell,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 4),
            };
            foreach (var pack in _packs) grid.Children.Add(PackButton(pack));
            _sections.Children.Add(grid);
        }
        if (ListError is { } error) Hint(PackErrorText(error.Reason));
        return _packs.Count == 0 && ListError is null;
    }

    private UIElement PackButton(StickerPackDto pack)
    {
        var panel = new StackPanel { Width = Cell };
        var items = pack.Stickers ?? [];
        StickerDto? tray = null;
        if (pack.TrayImageId is { } trayId) tray = items.FirstOrDefault(item => item.Id == trayId);
        if (tray is null && pack.PreviewImageIds is { } previews)
        {
            foreach (var id in previews)
            {
                tray = items.FirstOrDefault(item => item.Id == id);
                if (tray is not null) break;
            }
        }
        tray ??= items.FirstOrDefault();
        Button button;
        if (tray is not null)
        {
            button = ItemButton(tray, SectionKind.Pack, () => OpenPack(pack));
        }
        else
        {
            button = new Button
            {
                Content = StickerGlyph(28),
                Padding = new Thickness(0),
                Margin = new Thickness(3),
                Width = Cell - 6,
                Height = Cell - 6,
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            };
            button.Click += (_, _) => OpenPack(pack);
        }
        ToolTipService.SetToolTip(button, pack.Name);
        panel.Children.Add(button);
        panel.Children.Add(new TextBlock
        {
            Text = pack.Name,
            FontSize = 11,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = Cell,
            Margin = new Thickness(3, 0, 3, 3),
        });
        return panel;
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
        if (_mode == Mode.Gifs) Show(Mode.Gifs);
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
    private void Section(string title, IReadOnlyList<StickerDto> items, SectionKind kind)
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
        foreach (var item in items) grid.Children.Add(ItemButton(item, kind));
        _sections.Children.Add(grid);
    }

    private Button ItemButton(StickerDto item, SectionKind kind, Action? open = null)
    {
        var key = (item.ChatId, item.MessageId);
        _known[key] = item;
        var cell = new Grid { Width = Cell - 12, Height = Cell - 12 };
        Image? picture = null;
        var failed = _failed.TryGetValue(key, out var reason);
        if (item.Path is { Length: > 0 } path && File.Exists(path))
        {
            _failed.Remove(key);
            failed = false;
            if (item.Lottie)
            {
                cell.Children.Add(LottieMark());
                ToolTipService.SetToolTip(cell, Loc.T("text.lottieStickerNotSupported"));
            }
            else
            {
                picture = new Image { Source = new BitmapImage(new Uri(path)) { DecodePixelWidth = 180 }, Stretch = Stretch.Uniform };
                cell.Children.Add(picture);
            }
        }
        else if (failed)
        {
            // Already failed this session: show the reason instead of asking again on every rebuild.
            var glyph = StickerGlyph(22);
            glyph.Opacity = 0.35;
            cell.Children.Add(glyph);
            ToolTipService.SetToolTip(cell, FailureText(reason ?? ""));
            _cells[key] = cell;
        }
        else
        {
            cell.Children.Add(new ProgressRing { Width = 22, Height = 22, IsActive = true });
            _cells[key] = cell;
            DownloadWanted?.Invoke(item);
        }
        if (item.HasAudio) cell.Children.Add(AudioBadge());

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
        var label = open is null ? Loc.T("text.sendSticker") : Loc.T("text.openStickerPack");
        ToolTipService.SetToolTip(button, label);
        _buttons[key] = button;
        _labels[key] = label;
        if (failed) ToolTipService.SetToolTip(button, FailureText(reason ?? ""));
        button.Click += (_, _) =>
        {
            var failedTap = _failed.ContainsKey(key);
            if (failedTap) RetryWanted?.Invoke(item);
            // A pack's tray is only its picture: a failed tray retries in the background but
            // must not trap the user outside the pack's other stickers.
            if (open is not null) open();
            else if (!failedTap) Picked?.Invoke(item);
        };

        var menu = new MenuFlyout();
        void Add(string text, Action action)
        {
            var entry = new MenuFlyoutItem { Text = text };
            entry.Click += (_, _) => action();
            menu.Items.Add(entry);
        }
        if (open is not null) Add(Loc.T("text.openStickerPack"), () => open());
        if (_failed.ContainsKey(key)) Add(Loc.T("text.retryDownload"), () => RetryWanted?.Invoke(item));
        if (HasWireHash(item.Id))
        {
            var isFavorite = kind == SectionKind.Favorites || _favorites.Any(candidate => candidate.Id == item.Id);
            if (isFavorite) Add(Loc.T("text.removeFromFavorites"), () => FavoriteChanging?.Invoke(item, false));
            else Add(Loc.T("text.addToFavorites"), () => FavoriteChanging?.Invoke(item, true));
            if (kind == SectionKind.Recents) Add(Loc.T("text.removeFromRecentStickers"), () => RecentRemoving?.Invoke(item));
        }
        if (menu.Items.Count > 0) button.ContextFlyout = menu;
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
