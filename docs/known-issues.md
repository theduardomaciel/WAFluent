# Known rough edges

Seams left in place on purpose. Each one has the symptom to watch for, where the code is, and what
to do if it turns into an issue. None of them is a bug we know of today.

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

## A call card and an album row have no row chrome

The `Call` template's row has no `Tag`, no `ContextRequested`, no `SelectCircle` and no row
`Background`; the `Album` row has a `Tag` but the same three are missing. So neither can be picked in
select mode, and neither opens the message menu on a right click, where every other row does.

**Next step if one is wanted:** add the missing pieces from any other row — `Tag="{x:Bind}"`,
`ContextRequested="Message_ContextRequested"`, `x:Name="SelectCircle"` and
`Background="{x:Bind helpers:Ui.SelectionTint(IsSelected), Mode=OneWay}"` — and check that a new call
card springing in (`Messages_ElementPrepared` reads the row's `Tag`) is what you want.

## The height of a row never seen is a guess, fixed for the chat

**Where:** `ChatLayout._estimate` (`src/Controls/ChatLayout.cs`) takes the height for rows it has not
measured once per chat and keeps it. That is what stopped the layout chasing its own measurements on
every pass, which was moving the conversation while it opened.

**Trade-off:** the total height of a chat is only exact where its rows have been measured, so the
scroll bar's length is a guess until you have scrolled through. What is on screen is exact, since the
view is pinned to the end and the rows next to it are measured for real.

## The scroll trace is gone

The trace that named the culprits above — every move of the conversation's view, and every ask to
move it, into `%TEMP%\wafluent-scroll.txt` — was removed once the work was done. It is in the history
if the scroll ever needs looking into again: `git show 4681bf0 -- src/MainWindow.xaml.cs`, a
`TraceScroll` helper and a line at each place the view is moved, run by a Debug build.
