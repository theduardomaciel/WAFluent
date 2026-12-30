# Settings expander feedback: stock vs chevron answer

A side-by-side of the settings expander headers in two builds, in light and dark mode. The prints
were taken by hand from the running app, hovering and pressing the Tema row. The glide change
(`a78ca80`) is deliberately **not** part of this comparison.

- **Stock** — commit `6209a26`, before the chevron work: the CommunityToolkit `SettingsExpander`
  default feedback.
- **Ours** — commit `1c2155b` (`444dc32` + `1c2155b`): hover and press answer at the chevron.

## What to look for

- **Stock washes the whole header row** on hover and on press — the entire card lights up, chevron
  included. The wash is subtle in light mode and obvious in dark mode.
- **Ours keeps the row pixel-still** and lights **only the chevron**: a subtle rounded fill around
  the glyph on hover, a fainter one while pressed. Verified by diffing the prints: the row is
  pixel-identical to rest, and only ~1k pixels inside the chevron chip change.
- **Rest is identical in both builds** — bare glyph, no fill — so the rest prints below are shared
  between the two columns.
- Hover and press fills differ by only a few RGB units by design, so those two rows look nearly
  identical in print; the pressed fill is the fainter one.
- The prints do not include the mouse cursor; the state is named in each row instead.

## Light mode

Rest, identical in both builds:

![Rest, light](screenshots/settings-expander/settings-expander-stock-light-rest.png)

| State | Stock (`6209a26`) | Ours (`1c2155b`) |
|---|---|---|
| Hover | ![Stock hover, light](screenshots/settings-expander/settings-expander-stock-light-hover.png) | ![Ours hover, light](screenshots/settings-expander/settings-expander-ours-light-hover.png) |
| Press | ![Stock press, light](screenshots/settings-expander/settings-expander-stock-light-press.png) | ![Ours press, light](screenshots/settings-expander/settings-expander-ours-light-press.png) |

## Dark mode

Rest, identical in both builds:

![Rest, dark](screenshots/settings-expander/settings-expander-stock-dark-rest.png)

| State | Stock (`6209a26`) | Ours (`1c2155b`) |
|---|---|---|
| Hover | ![Stock hover, dark](screenshots/settings-expander/settings-expander-stock-dark-hover.png) | ![Ours hover, dark](screenshots/settings-expander/settings-expander-ours-dark-hover.png) |
| Press | ![Stock press, dark](screenshots/settings-expander/settings-expander-stock-dark-press.png) | ![Ours press, dark](screenshots/settings-expander/settings-expander-ours-dark-press.png) |

## Where the code is

- **Row feedback neutralized** — the settings panel's `StackPanel.Resources` in
  [`src/MainWindow.xaml`](../src/MainWindow.xaml) point the header's `PointerOver` and `Pressed`
  brushes at the row's rest fill and border, so hover and press no longer wash the row.
- **The chevron chip** — `SetupExpanderChevrons` in
  [`src/MainWindow.Settings.cs`](../src/MainWindow.Settings.cs). The toolkit hosts its chevron in a
  `ContentControl`, whose own template draws no background, so the theme's chevron brushes never
  painted; a small template patch paints the container from those same stock brushes and lights an
  overlay from the header's own visual states (`PointerOver`/`Pressed` and their `Checked` twins).
- **Clickable cards keep their feedback** — the About link cards get the toolkit's row hover and
  press back from [`src/Styles/SettingsCardHover.xaml`](../src/Styles/SettingsCardHover.xaml),
  since the panel-wide neutralization would otherwise strip it from them too.

## Verification

Diffing the prints against each build's rest print: in stock, hover and press change 1.8k–21k
pixels, all confined to the header row; in ours, the row is pixel-identical to rest and only the
chevron chip area changes (~1k pixels). The prints above are the same evidence, by eye.
