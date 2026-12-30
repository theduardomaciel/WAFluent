# Sticker pack decision and restoration plan

## Current decision

The official first-party sticker-pack browser was removed because WAFluent has no Lottie renderer and the browser is not worth maintaining as a half-supported feature. The sticker panel is again only **GIF | Stickers**. The pack tab, discovery/store requests, cache, core HTTP module, commands, events, DTOs, and localized pack strings were removed together; the core and UI must be built and shipped together.

This removal does not remove ordinary stickers. Favorites, recents, GIF search/trending, static and animated WebP stickers, sending/forwarding, audio-sticker metadata, and the explicit unsupported-TGS state remain. Incoming `stickerPackMessage` rows still extract their name as text, and media sniffing still recognizes a sticker-pack thumbnail for a possible future shared-pack viewer.

Databases written by unreleased pack builds can retain inert `pack:*` media rows and files; Settings › Storage may still count them. They have no panel or send path now, and no migration is added solely for those unreleased rows.

## Restoring official first-party packs

The Phase 4 implementation is commit `73d0537f95ea047ec558401d40a0f8c1cc8dfeef`. Use `git show 73d0537f95ea047ec558401d40a0f8c1cc8dfeef` as a restoration reference, not as a blind revert: later sticker, media, and protocol work must be preserved.

Restoration needs a separate decision and the Lottie work in [sticker-lottie-plan.md](sticker-lottie-plan.md) for official TGS content. It should restore the core and UI protocol as one change, with ordinary sticker regression tests and a real pack fixture.

## User-created pack inventory

No user-pack list/inventory API was found in whatsapp-rust, wacore, wacore-appstate 0.9, the app-state schemas, or the captured WhatsApp Web modules.

- `Client::fetch_sticker_pack` accepts an arbitrary string mechanically, but its documented endpoint is the first-party CDN (`cat=sticker_pack_data`). Server behavior for a user-pack ID is unverified and must not be treated as an inventory API.
- Captured Web fetch actions are first-party/discovery only. `WAWebStickerPackStickerCollection.fetch` returns without fetching for a non-first-party collection.
- The captured Web UI did not expose the user's own packs. A private mechanism behind the sticker-maker flow cannot be excluded without a new, explicitly authorized targeted capture.

Ordinary sticker messages also do not carry a pack ID in the protobuf. Web recovers pack identity from embedded WebP metadata; the Rust dependency currently exposes only WebP animation detection, so this is not an existing inventory source either.

## Possible shared `USER_CREATED` pack viewer

A pack shared as a `stickerPackMessage` is a separate, feasible prototype that does not need an inventory API. The protobuf carries the pack ID, name, publisher, sticker metadata, encrypted ZIP references, and thumbnail references. wacore implements `Downloadable` for the pack ZIP as `MediaType::StickerPack`. WAFluent currently reduces this message to `💟 Sticker pack: <name>`.

A real implementation still needs all of the following:

1. Capture and inspect a real shared `USER_CREATED` message, with explicit authorization, to verify field population and acceptance behavior.
2. Download and decrypt the pack ZIP through the existing media pipeline.
3. Add an app-owned bounded ZIP reader. wacore's ZIP module is a store-only writer, not a reader. Map protobuf `Sticker.fileName` values to entries and reject traversal, duplicates, encryption, unknown entries, excessive sizes, and compression ratios.
4. Re-check Web's captured reference limits before implementation: 64 MiB input, 1 MiB per entry, 61 MiB total output, and 128 entries. These are reference values, not limits WAFluent currently enforces.
5. Download the thumbnail separately; the thumbnail fields do not currently have their own `Downloadable` implementation.
6. Add storage/projection, pack UI, and tests for static WebP, animated WebP, and explicitly unsupported TGS entries. A real shared-message test remains required before calling the prototype supported.

This would display a pack received in a chat, not browse every pack installed on the phone.
