# Lottie sticker support plan

## Current state

Lottie stickers (`application/was`, normally `.tgs`) are recognized throughout the sticker pipeline, but WAFluent deliberately shows an explicit `TGS` unsupported state in sticker tiles and the lightbox. They are not passed to the WebP decoder, and no Lottie package or renderer is currently referenced.

Lottie was deferred during the Phase 4 sticker work because correct support is not an isolated decoder change: chat bubbles, the sticker panel, the lightbox, bounded archive loading, player lifecycle, and a rendering self-test all need coverage.

## Verified implementation candidate

- Official package: `CommunityToolkit.WinUI.Lottie` version `8.2.250604`.
- Package target: `net9.0-windows10.0.18362`, compatible with the app's `net10.0-windows10.0.26100.0` target.
- Current Windows App SDK reference: `Microsoft.WindowsAppSDK` `2.5.1`.
- `LottieVisualSource` provides `SetSourceAsync(IInputStream)` and `TryCreateAnimatedVisual(Compositor, out diagnostics)`.
- `AnimatedVisualPlayer` provides `PlayAsync(fromProgress, toProgress, looped)`, `Pause`, `Resume`, and `Stop`.

Confirm the package version and API surface again when implementation starts; these facts describe the researched candidate, not an integration already present in the project.

## Implementation steps

1. Add the official package and a bounded TGS loader. Accept gzip-compressed JSON, ZIP archives containing one JSON animation, or raw JSON. Reject nested archives, encryption, path traversal, excessive compression ratios, and bodies above a fixed byte limit. Never load an unbounded archive into memory.
2. Validate the parsed animation before creating a visual source. Require a positive frame rate, nonzero dimensions, bounded `ip`/`op`, and a `layers` array; reject malformed `v`, `ip`, `op`, `layers`, `fr`, `w`, and `h` values with the existing honest media-failure path.
3. Cache decoded sources by stable sticker file hash with a small bounded LRU (proposed maximum: two entries), since animated sources and their composition resources are expensive. Return evicted sources to the composition lifecycle rather than retaining players indefinitely.
4. Integrate one reusable Lottie visual into `StickerView`, then use the same loading and failure contract in `StickerPanel` and the lightbox. Preserve the existing animated-WebP and audio-sticker paths unchanged.
5. Tie playback to visibility and lifecycle: start only while visible, pause when a row is recycled or the window is hidden, resume when appropriate, and stop/release on unload. Loop only while the sticker is actively shown; do not leave off-screen composition players running.
6. Keep metadata, reupload, forwarding, favorites, recents, and pack behavior shared with other sticker types. Lottie support must not create a second send or mutation pipeline.
7. Add `WAFLUENT_SELFTEST=lottie` with a generated minimal TGS fixture. Exercise gzip, ZIP, and raw JSON inputs; malformed and oversized inputs; source creation; play/pause/resume/stop; recycling; and cache eviction. Report diagnostics and rendered frames, not merely a successful file parse.

## Acceptance criteria

- A real official-pack TGS sticker renders in chat, the sticker panel, and the lightbox at its proper aspect ratio.
- Scrolling and window transitions do not leave hidden animations playing or grow memory without bound.
- Invalid or unsupported archives show a retryable, specific failure instead of a blank tile or decoder crash.
- Sending, forwarding, reuploading, favoriting, and removing the sticker from recents behave like the already-supported sticker types.
- The self-test demonstrates actual visual creation and playback; a successful JSON parse alone is not sufficient.
