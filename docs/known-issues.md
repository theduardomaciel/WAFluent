# Known rough edges

Seams left in place on purpose. Each one has the symptom to watch for, where the code is, and what
to do if it turns into an issue. Most are seams with nothing wrong on screen today; the sticker
panel's colours are the one blemish here that is wrong now and left on purpose. The last entry is
not a seam: an undiagnosed crash, written down with what the dumps said so the next look starts from
there instead of from the beginning.

## A chat's scroll can still carry into the next one

**Watch for:** flicking up a long chat and opening another, and the new one travelling on by itself.

**Where:** `ScrollToStart` in [`src/MainWindow.xaml.cs`](../src/MainWindow.xaml.cs) drops the wheel
glide (`SmoothScroll.Halt`) and cancels the gesture where it is tracked
(`UIElement.CancelDirectManipulations`, on the scroll view and on its content).

**Why it could come back:** the conversation has one `ScrollViewer` for every chat. A trackpad's two
fingers drive it as a manipulation whose momentum the scroll view works out for itself, and that
momentum is not tied to the rows it was started on.

**Next step if it does:** per-chat scroll state — each chat remembers its own offset and it is put
back when that chat opens, instead of one view serving all of them. That also buys "opens where you
left it", which WhatsApp Desktop does for a handful of recent chats.

## The end is only held for a second and a half after a jump

**Watch for:** a chat opened at its end whose last message is cut off, or a small gap below it.

**Where:** `HoldBottom` (`_holdBottomUntil`, 1,500 ms) in `src/MainWindow.xaml.cs`. While it lasts,
each height change of the conversation pins the view back to the end, which is what keeps the last
message in sight while rows measure in and photos decode.

**Next step if it does:** re-arm the window whenever the view is found at the end, so a photo that
decodes late still leaves the end in sight, instead of only the first second and a half after a jump.

## A move of the view can be read as a scroll when it isn't

**Watch for:** a chat opening a little short of its end, now and then.

**Where:** `MessagesScroller_ViewChanged` treats an intermediate move away from the end as the
pointer taking over (`Taken()`), after a 250 ms landing window and beyond a 24 px margin. The landing
window is what stops the jump from the last chat's offset to the new chat's end being mistaken for a
scroll; the margin covers small settles.

**Why it's a heuristic:** a trackpad raises no wheel event this app can hear, so the view's own moves
are all there is to read. A settle that moves more than 24 px *after* the landing window would still
be taken for a scroll, which drops the hold and lets the chat open short.

## A chat is handed over two or three times when it opens

**Watch for:** a chat that takes twice as long to open as it should, or flickers as it does — the
conversation is laid out twice or three times (`0 rows`, then the messages, then the messages
again). That repetition is what made a chat's opening jump before the same-chat rule was added.

**Where:** `ScrollToStart`'s `_startedChat` / `_scrolledThisChat` rule uses the offset being more
than half a viewport from the end to decide that a second handing-over should leave you where you
are, rather than take you back to the end.

**Why it matters:** the rule is a heuristic over a repeated load. If a chat ever opens at the top, or
jumps to the end from where you'd scrolled, that half-viewport test is the first thing to look at.

## Messages without a link can be as wide as the pane

Link messages are held to the card's 420 px (`Ui.LinkMessageWidth`), so the card fills its bubble;
every other message is as wide as its longest line. That asymmetry is deliberate — the card has to
fill the bubble — but it does mean a long paragraph runs the full width while a link does not.

**Next step if it looks wrong:** cap all text bubbles the way WhatsApp does (~420 px), rather than
only the ones that carry a card.

## Runs have no time in them

**Where:** `UpdateRuns` / `SameRun` in `src/ViewModels/MainViewModel.cs` group by sender, direction
and a break at a day, a notice or someone else's message — but not by time.

**Watch for:** a message sent hours after the previous one from the same person still counted as the
same run, so only the first bubble of the two carries their name.

**Next step if it does:** break a run when the gap between two messages passes a threshold, the way
WhatsApp does; it changes the tail and the name together, as both follow from `UpdateRuns` calling a
message the first of its run.

## The sticker panel keeps the theme it was built in

**Watch for:** the GIF | Stickers pill at the bottom of the panel staying near-white in the dark
theme, and the empty-state line — "no stickers yet", "the GIF search isn't set up" — keeping the
first theme's grey, which reads washed out on the other one. Most visible after Windows switches
light/dark on its own, and with High Contrast turned on, where the tiles around the pill do move to
the system colours and the pill does not.

**Where:** the panel is made once, the first time the sticker button is clicked, and kept for the
window's life ([`src/MainWindow.Media.cs`](../src/MainWindow.Media.cs), `if (_stickerFlyout is null)`).
Its pill — a `Border` built in the constructor, filled with `CardBackgroundFillColorDefaultBrush` and
stroked with `CardStrokeColorDefaultBrush` — and `_empty.Foreground` (`TextFillColorSecondaryBrush`)
are read there and never again: the panel has no `ActualThemeChanged` hook of its own, and the only
one in the file is on `StickerGlyph`, which hangs off buttons made later. Everything *inside* the
scroller is rebuilt by `Show()` — which `SetItems`, a tab click, a GIPHY answer and every open call —
so those re-read the current theme at the next rebuild. A panel left open across a theme change keeps
them too until something rebuilds it: `FileCardBrush` behind the GIF tiles, `SubtleFillColorSecondaryBrush`
in the eight placeholders, the "Powered by GIPHY" line and the selected tab's highlight.

**Next step if it does:** hold the pill in a field, and on `ActualThemeChanged` re-read its two
brushes and `_empty.Foreground`, then `Show(_showGifs)` to rebuild the content under it. `AlbumGrid`
and `Bubble` already do the equivalent, and are the shape to copy.

## The height of a row never seen is a guess, fixed for the chat

**Where:** `ChatLayout._estimate` (`src/Controls/ChatLayout.cs`) takes the height for rows it has not
measured once per chat and keeps it. That is what stopped the layout chasing its own measurements on
every pass, which was moving the conversation while it opened.

**Trade-off:** the total height of a chat is only exact where its rows have been measured, so the
scroll bar's length is a guess until you have scrolled through. What is on screen is exact, since the
view is pinned to the end and the rows next to it are measured for real.

## The frame a page of older history lands on can be short of rows

**Watch for:** a band of empty conversation for a single frame as an older page arrives while
scrolling, worst in the middle of a long chat. What does *not* happen any more is the content jumping
onto the new page: the messages being read stay where they are.

**Where:** `ChatLayout.MeasureOverride` counts the rows that land in front of the first one
(`_prepended`), reads the realization rect as if the view had already moved down by their height,
places the rows it finds there — the ones that were on screen, still realized, nothing built — and
then asks the window to move, through `Prepended`. `RowsWentInAbove` / `KeepView` in
`src/MainWindow.xaml.cs` answer with a `ChangeView`, and ask again a turn later if the scroll view
would not take it while measuring.

**Why it can show:** the move is asked for from inside a measure pass. When the scroll view takes it
only on a later turn, the frame in between has its rows placed where they now are and the offset
still where it was, so the top of the viewport is left uncovered. Measured at up to 71 px — a row or
two — against 60 px for frames that moved nothing, once per page arrival.

**Next step if it does:** place the rows at their old coordinates on the pass that moves the view,
and let the next pass place them where they are; the offset then always arrives before the rows move.

## The scroll trace is gone

The trace that named the culprits above — every move of the conversation's view, and every ask to
move it, into `%TEMP%\wafluent-scroll.txt` — was removed once the work was done. It is in the history
if the scroll ever needs looking into again: `git show 4681bf0 -- src/MainWindow.xaml.cs`, a
`TraceScroll` helper and a line at each place the view is moved, run by a Debug build.

## An audio that isn't Opus has nothing to play it

**Watch for:** an audio message — the one wearing headphones instead of the sender's picture — whose
play button turns into the warning triangle the moment it is pressed, with `playing a voice note
failed: … SourceNotSupported … 0xC00D36C4` in `%LOCALAPPDATA%\WAFluent\app.log` and the file sitting
in `media\<chat>\` all the same. Pressing it again does no more than the first press did.

**Where:** `AudioPlayback.Open` ([`src/Services/AudioPlayback.cs`](../src/Services/AudioPlayback.cs))
falls back only for a path ending `.ogg`, and what it falls back to is `VoiceRecorder.DecodeToWav` —
a Concentus **Opus** decoder. Windows' own stack has no Ogg demuxer on this PC (the optional package
that adds one, Web Media Extensions, is not installed here; only the video extensions are), so every
Ogg file takes that road, and an Ogg holding Vorbis instead of Opus reaches the decoder and is turned
away.

**Why it hasn't bitten yet:** everything WhatsApp sends as a voice note is Ogg Opus. Twelve notes on
this machine were read, every one of them `audio/ogg; codecs=opus`, mono 48 kHz. The gap is open for
a *forwarded* audio file, which can hold whatever the sender's client would take.

**Not the file's name:** the core files an audio attachment whose mime it cannot name as `.ogg`
(`extension()` in [`core/src/media.rs`](../core/src/media.rs), `media_type == "audio"`), which looks
like it would hand Windows the wrong handler and stop a WAV or a FLAC from playing. It does not:
Windows reads the first bytes and picks by content, so a WAV or an MP3 called `.ogg` still opens
(both tried, as were FLAC, AAC in `.m4a` and Opus in WebM; only the two Ogg files failed). What stays
wrong is the name that Save as and a drag out put on the file.

**Next step if it does:** read the Ogg's first packet before choosing a decoder — `OpusHead` is what
Concentus takes, `\x01vorbis` is the other thing an Ogg can hold — and either bring a Vorbis decoder
alongside Concentus or say in the bubble what the file is instead of failing quietly. The same
sniffing would let a file be named after what it holds rather than after its mime.

## The window dies on its own, and the dump blames the heap rather than the code

**Watch for:** the window getting slow and clunky over a long session — scrolling worst — and then
closing by itself, Visual Studio's output ending at `0xc000027b` in `CoreMessagingXP.dll`. Also
deaths with no slowdown before them, and with nothing on screen to connect them: six in the 27 hours
of 26–27 December, four of them `0xc0000374` (heap corruption) in `ntdll.dll`, one an access
violation inside `clrjit.dll`, one the `0xc000027b`. The minidumps are kept in
`%LOCALAPPDATA%\CrashDumps`.

**Where:** not in the app's own log, which is what makes it slippery. `%LOCALAPPDATA%\WAFluent\crash.log`
caught the mechanism twice (08:16 and 23:29 on 27 December):

```
System.NullReferenceException
   at System.Runtime.InteropServices.Marshal.Release(IntPtr pUnk)
   at WinRT.IObjectReference.Release()  ObjectReference.cs:line 413
   at WinRT.IObjectReference.Dispose()  line 384
   at WinRT.IObjectReference.Finalize() line 150
   at System.GC.RunFinalizers()
```

The dump for the 16:39 crash (`WAFluent.exe.16632.dmp`, thread `0x66c8`) has that same managed stack
underneath the heap corruption: the heap was found damaged *inside* `Marshal.Release`, on the
finalizer thread.

**Why:** a WinRT object's COM pointer is being released after the object behind it is gone — a
reference released twice, or released by both its wrapper and its owner. That never fails where the
mistake is: it damages the native heap, and the next allocation anywhere finds it, which is why the
dumps point at the JIT, at XAML and at CoreMessaging instead of at the code that did it. The
`0xc000027b` is the same family one step later: `E_UNEXPECTED` (0x8000FFFF) recorded at `combase`,
the managed↔native boundary, with the fail-fast raised out of the window's message dispatch and
nothing reaching `App.UnhandledException`. That is the shape of an exception thrown in a callback
WinUI makes outside its own dispatch — a `CompositionTarget.Rendering` handler, a composition
batch's `Completed`, a `SizeChanged`.

The slow decline is a separate observation, not a proven cause: the same session threw sixty-odd
`OperationCanceledException`s (work cancelled and begun again) and one `COMException 0x80070490`
"Element not found" at startup. The latter is what WinUI throws from `TransformToVisual` and
`GetElementVisual` on an element whose visual is not in a live tree — which `SmoothScroll.Frame`
does once a row has been recycled, and which the picture viewer's `SizeChanged` handlers do if the
lightbox has gone.

The zoom and pan work of 28 December is not implicated: the first crash was 26 December 21:35, hours
before those commits.

**Not the machine, as far as the machine can say:** no WHEA (machine check) events, no bug check, no
`disk`/`stornvme`/NTFS retries, the NVMe reporting `Healthy`, no memory-diagnostics record, no
unclean shutdown, and no other process on this PC has hit heap corruption. The RAM is soldered
LPDDR5 at 4800 MT/s, where a failing cell would show in none of those logs — one `mdsched.exe` run,
or MemTest86 overnight, is what would settle it.

**Where it stands on 28 December:** ten dumps are kept — eight WER minidumps in
`%LOCALAPPDATA%\CrashDumps` (26 Dec 21:36 through 28 Dec 04:06) and two full procdump dumps of the
Release build (`%TEMP%\wafleak\dumps\crash.dmp`, `crash-1.dmp`, 28 Dec 04:53/04:54). Eight are
`0xc0000374` in `ntdll.dll` at one of three offsets (`0x112F75`, `0x1675A4`, `0x166F44`); two are
`0xc0000005` in `coreclr.dll+0x35948F` — one of them on the finalizer thread in
`Marshal.Release ← IObjectReference.Finalize`, the other in `IObjectReference..ctor`
(`GC.AddMemoryPressure`), both the same instruction: a COM pointer used after its object is gone.
The 27 Dec 19:41 death is the same family at the boundary: `E_UNEXPECTED` at `combase+0x3CA1A`.

A reproducer was built to force the finalizer path: `WAFLUENT_SELFTEST=churn` opens the test chat(s),
scrolls up and down in cycles while a second task forces a full GC with finalizers every 150 ms, and
ends its report (`%TEMP%\wafluent-selftest.txt`) with a tally of every manual native-release site that
ran ([`src/Helpers/NativeAudit.cs`](../src/Helpers/NativeAudit.cs)). In that scenario the only
manual-release paths that execute are the animated-sticker workers closing their own file (37–285 a
run), one `CircleImage` stream and one tray dispose. The H264 encoder, the shell icon path, the
secret store and the media buffers never run there — they belong to calls and settings, not to
scrolling. Two findings came out of the tally:

- `AnimatedWebp.Stop` disposing `player.Stream` while the worker was parked in `GetFrameAsync` was
  exactly the shape of this crash — a stream closed underneath an in-flight native read, damage that
  surfaces later anywhere. Fixed in `2655e1a`: each worker now owns its stream and decoder and closes
  the stream only in its own `finally`; `Stop` only cancels. **Every dump on record predates that
  commit** (last crash 28 Dec 04:54, fix committed 05:01).
- `MainWindow.Memory`'s release/restore never ran at all: `ElementClearing` fires (1,567–1,714
  times per churn run) but by then the repeater has already taken the row's `DataContext` back, so the
  `DataContext: Message` pattern matched zero times and no row ever dropped its pictures. Fixed to
  match on the row's `Tag` (which is where the templates put the message), so rows now really do let
  go of their pictures when they scroll away and take them back when they return.

After the fix: 0 crashes in 40 churn runs on the current build (28 of them with full page heap on —
`GlobalFlag=0x2000000`, `PageHeapFlags=0x3` under Image File Execution Options, set for the experiment
and removed again afterwards; page heap covers the process heap, not the COM heap where these WinRT
objects live). The reproducer did not reproduce the crash even on the pre-fix build (0/10), so there
is no before/after rate yet — the evidence is that all dumps predate the fix plus an audit showing no
remaining release path that runs in the crash scenario. Not proof; the hypothesis stands.

**Next step if it does:** give the failure somewhere to land before chasing the object.

1. Keep a full dump: `HKLM\SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps\WAFluent.exe`
   with `DumpType` 2. The minidumps kept so far hold the stacks and nothing of the heap, so
   `dumpheap`/`gcroot` cannot name the object being released. The two full procdump dumps are in
   `%TEMP%\wafleak\dumps\`.
2. Get a before-rate: run the pre-`2655e1a` build (Release, where the 04:53 deaths happened) through the
   churn reproducer 15–20 times and count deaths, against the 0/40 on the fixed build.
3. Wrap the frame steps in a `try`/`catch` that writes to `AppLog` and stands the step down:
   `SmoothScroll.Frame` ([`src/Helpers/SmoothScroll.cs`](../src/Helpers/SmoothScroll.cs)), `DragFrame`
   and the `_widthAnimation` lambda ([`src/MainWindow.ChatListPane.cs`](../src/MainWindow.ChatListPane.cs)),
   the `Glide` step ([`src/MainWindow.Lightbox.cs`](../src/MainWindow.Lightbox.cs)). Add a
   first-chance logger under `#if DEBUG` in `App`'s constructor — skipping `OperationCanceledException`
   and capped at ten a second — so an exception swallowed at the WinRT boundary is written with its
   stack, which is the only place those are visible at all.
4. Remaining cross-thread `Dispose`s to bisect if it comes back: `GifPlayer.LetGo` disposing a
   `MediaPlayer` on a thread-pool thread (audited 28 Dec: the view is detached on the UI thread
   first, so no XAML use overlaps the dispose), the `VideoPreload` handover, and the camera and
   audio buffers in `CallCamera`/`CallAudio` (calls only; not exercised by the churn reproducer).
