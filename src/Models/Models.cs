using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace WhatsAppNative.Models;

/// <summary>Sent → Delivered → Read in that order; Pending/Failed are local states before "Sent".</summary>
public enum Delivery { None, Sent, Delivered, Read, Pending, Failed }

public enum MessageKind { Text, Image, File, DateDivider, Voice, Sticker, Video, Location, Contact, Poll, System, Album, Call }

/// <summary>One poll option: who picked it, and whether you did.</summary>
public sealed class PollOption
{
    public required Message Owner { get; init; }
    public string Name { get; init; } = "";
    public IReadOnlyList<string> Voters { get; init; } = [];
    public bool Selected { get; init; }
    /// <summary>Share of everyone who voted (the bar's length).</summary>
    public double Fraction { get; init; }
    /// <summary>Votes for this option; -1 while it is just the voters' own count, so a poll that
    /// hides its voters can show the count without the names.</summary>
    public int VoteCount { get; init; } = -1;
    public int Count => VoteCount >= 0 ? VoteCount : Voters.Count;
    public string CountLabel => Count > 0 ? Count.ToString() : "";
    public bool Multi => Owner.PollMulti;
}

/// <summary>A shared contact card: the name and the numbers from its vCard.</summary>
public sealed record ContactCard(string Name, IReadOnlyList<string> Phones)
{
    public string Phone => Phones.Count > 0 ? Phones[0] : "";
}

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class Message : Observable
{
    private string? _mediaPath;
    private bool _mediaFailed;
    private Delivery _delivery;

    /// <summary>WhatsApp message id; a temporary one while an outgoing message is being sent.</summary>
    public string Id { get; set; } = "";
    public MessageKind Kind { get; init; }
    public bool IsOutgoing { get; init; }
    public string Text { get; init; } = "";
    private string _time = "";
    /// <summary>"18:27" (or "6:27 pm"): changes with Settings › Use 24-hour time.</summary>
    public string Time { get => _time; set { if (Set(ref _time, value)) Raise(nameof(TimeSpacer)); } }
    public DateTime Timestamp { get; init; }
    public long UnixTs { get; set; }
    public Delivery Delivery { get => _delivery; set => Set(ref _delivery, value); }

    private bool _hasTail = true;

    /// <summary>
    /// Gets the tail: the point off its top corner. A bubble draws one when there is no bubble
    /// above it in the run to continue from, so it is the first of a run, and also the first
    /// after a message drawn without a bubble of its own (a sticker, an emoji-only message).
    /// </summary>
    public bool HasTail
    {
        get => _hasTail;
        set => Set(ref _hasTail, value);
    }

    private bool _startsRun = true;

    /// <summary>First of a run: it says who wrote it. The rest of the run needn't.</summary>
    public bool StartsRun
    {
        get => _startsRun;
        set
        {
            if (!Set(ref _startsRun, value)) return;
            Raise(nameof(ShowSenderName));
            Raise(nameof(ShowSenderAvatar));
        }
    }

    // ───── Corners that follow the bubble (iMessage style) ─────

    /// <summary>A picture (4 px from the bubble's edge): its top touches unless a reply sits above, its bottom unless a caption follows.</summary>
    public Microsoft.UI.Xaml.CornerRadius PictureCorners => Helpers.Ui.InsetCorners(!HasReply && !IsForwarded, !HasText, 4);
    public Microsoft.UI.Xaml.CornerRadius VideoCorners => IsVideoNote ? new(MediaWidth / 2) : Helpers.Ui.InsetCorners(!HasReply && !HasHeader, !HasText, 4);
    public Microsoft.UI.Xaml.CornerRadius MapCorners => Helpers.Ui.InsetCorners(!HasReply && !HasHeader, !HasPlaceText, 4);
    /// <summary>A document card sits 6 px in; nothing follows it in the iMessage style.</summary>
    public Microsoft.UI.Xaml.CornerRadius FileCardCorners => Helpers.Ui.InsetCorners(!HasReply && !IsForwarded, true, 6);
    /// <summary>A document's first-page preview: the card's top corners, square at the bottom.</summary>
    public Microsoft.UI.Xaml.CornerRadius FileThumbCorners => new(FileCardCorners.TopLeft, FileCardCorners.TopRight, 0, 0);
    /// <summary>A link preview sits 4 px in, above the text.</summary>
    public Microsoft.UI.Xaml.CornerRadius LinkCardCorners => Helpers.Ui.InsetCorners(!HasReply && !HasHeader, false, 4);

    private int _jumbo = -1;

    /// <summary>Only emoji (up to ten): shown big, without a bubble.</summary>
    public bool IsJumbo => Kind == MessageKind.Text && !HasReply && !IsDeleted && !HasLink && JumboCount > 0;
    private int JumboCount => _jumbo >= 0 ? _jumbo : _jumbo = Helpers.EmojiText.JumboCount(Text);
    public double JumboSize => Helpers.EmojiText.Size(JumboCount);

    /// <summary>
    /// Drawn without a bubble of its own: a sticker, or an emoji-only message. A bubble that
    /// follows one has nothing above it to continue from, so it takes the tail.
    /// </summary>
    public bool Floats => Kind == MessageKind.Sticker || IsStickerPair || IsJumbo;



    /// <summary>Just sent or received: its bubble springs in when it first appears.</summary>
    public bool AnimateIn { get; set; }
    // ───── Reactions ─────

    private IReadOnlyList<string> _reactions = [];
    private string _myReaction = "";

    /// <summary>One emoji per person who reacted, oldest first (yours included).</summary>
    public IReadOnlyList<string> Reactions
    {
        get => _reactions;
        set { _reactions = value; Raise(nameof(Reactions)); Raise(nameof(Reaction)); }
    }

    /// <summary>A channel post's reactions as WhatsApp counts them: the most used emoji and the total ("😢❤️🙏 430").</summary>
    public string ReactionSummary { get; init; } = "";

    /// <summary>A channel post's reactions, most used first: each emoji and how many.</summary>
    public IReadOnlyList<(string Emoji, long Count)> PostReactions { get; init; } = [];

    /// <summary>How often a channel's post has been forwarded ("35", "1.2k"; "" when never, or not known).</summary>
    public string ForwardCount { get; init; } = "";

    /// <summary>A channel's post: centred in the pane, in one column with the others.</summary>
    public bool IsPost { get; init; }

    /// <summary>Your reaction, or "".</summary>
    public string MyReaction { get => _myReaction; set => Set(ref _myReaction, value); }

    /// <summary>The pill under the bubble: up to three different emoji, plus the count when more than one person reacted.</summary>
    public string Reaction
    {
        get
        {
            if (ReactionSummary.Length > 0) return ReactionSummary;
            if (_reactions.Count == 0) return "";
            var distinct = string.Concat(_reactions.Distinct().Take(3));
            return _reactions.Count > 1 ? $"{distinct} {_reactions.Count}" : distinct;
        }
    }

    /// <summary>Shown above incoming messages in groups.</summary>
    public string SenderName { get; init; } = "";

    /// <summary>Who wrote it (their JID), so their picture can be filled in when it arrives.</summary>
    public string Sender { get; init; } = "";

    /// <summary>Groups: the sender's number as WhatsApp writes it, when the app knows it.</summary>
    public string SenderPhone { get; init; } = "";

    private string? _senderAvatar;
    /// <summary>Groups: the sender's picture, beside their name. Without one they get their initial.</summary>
    public string? SenderAvatar
    {
        get => _senderAvatar;
        set => Set(ref _senderAvatar, value);
    }

    /// <summary>
    /// The circle beside a group's bubble: only the first of a run carries it, as WhatsApp does,
    /// so a run of messages from one person reads as one column with a face at its top.
    /// </summary>
    public bool ShowSenderAvatar => ShowSender && StartsRun;

    // ───── Attachments (image, sticker, voice) ─────

    /// <summary>The message has a downloadable attachment.</summary>
    public bool HasMedia { get; init; }

    /// <summary>Downloaded file; null while downloading (or not yet requested).</summary>
    public string? MediaPath
    {
        get => _mediaPath;
        set { if (Set(ref _mediaPath, value)) { Raise(nameof(IsMediaLoading)); Raise(nameof(HasMediaFile)); } }
    }

    public bool MediaFailed
    {
        get => _mediaFailed;
        set { if (Set(ref _mediaFailed, value)) Raise(nameof(IsMediaLoading)); }
    }

    private string? _mediaFailureReason;
    /// <summary>The core's current download error; cleared by a success or an explicit retry.</summary>
    public string? MediaFailureReason
    {
        get => _mediaFailureReason;
        set => Set(ref _mediaFailureReason, value);
    }

    public bool HasMediaFile => _mediaPath is not null;
    public bool IsMediaLoading => HasMedia && _mediaPath is null && !_mediaFailed && (AutoDownloads || _downloadRequested);

    private bool _downloadRequested;
    /// <summary>Videos and documents download when clicked, not by themselves.</summary>
    public bool DownloadRequested
    {
        get => _downloadRequested;
        set { if (Set(ref _downloadRequested, value)) Raise(nameof(IsMediaLoading)); }
    }
    private bool _isUploading;

    /// <summary>Yours, still uploading: a ring with ✕ over it, "Uploading..." under documents.</summary>
    public bool IsUploading { get => _isUploading; set => Set(ref _isUploading, value); }

    public bool AutoDownloads => Kind is MessageKind.Image or MessageKind.Sticker or MessageKind.Voice || IsGif;

    // ───── Previews and per-kind details ─────

    /// <summary>The sender's small JPEG preview, base64: shown while the file downloads, or for good (maps, links).</summary>
    public string? Thumb { get; set; }
    public bool HasThumb => !string.IsNullOrEmpty(Thumb);

    /// <summary>Voice note (with the sender's picture) rather than an audio file (headphones).</summary>
    public bool IsVoiceNote { get; set; } = true;

    /// <summary>
    /// A row of stickers: an album whose items are stickers, made when consecutive ones are
    /// grouped two to a row the way WhatsApp shows them (see MainViewModel.PairStickers). It
    /// floats like a single sticker — no bubble, its own spacing — because that is what it is.
    /// </summary>
    public bool IsStickerPair => Kind == MessageKind.Album && AlbumItems is { Count: > 0 } items && items[0].Kind == MessageKind.Sticker;

    /// <summary>What the row draws: its album's stickers, or just itself.</summary>
    public IReadOnlyList<Message> Items => AlbumItems ?? (Message[])[this];

    /// <summary>
    /// How wide a sticker row is: two places for a row of stickers, one for a sticker on its own.
    /// The grid would otherwise take the room of two places for a single sticker, and the time
    /// chip under it would sit out past the empty second place.
    /// </summary>
    public double StickerRowWidth => Items.Count > 1 ? 2 * StickerTile + StickerGap : StickerTile;

    /// <summary>The side of a sticker's square, as the phone draws it.</summary>
    public const double StickerTile = 150;

    /// <summary>
    /// The space between two stickers of a row, across and down: the phone sets them a tenth of a
    /// sticker apart, so a group of them reads as a grid and not as one packed block.
    /// </summary>
    public const double StickerGap = StickerTile / 10;

    /// <summary>
    /// A floating message (a sticker) with a bubble directly above it: the row gives it a little
    /// more room than two bubbles give each other (see <see cref="Helpers.Ui.FloatPadding"/>).
    /// </summary>
    public bool RoomAbove { get; set; }

    /// <summary>Videos: a looping GIF, or a round video message.</summary>
    public bool IsGif { get; set; }

    /// <summary>
    /// A sticker the phone sent with sound. WhatsApp marks these in the wrapper around the
    /// sticker, which is the only thing that says the file carries a track; the chat shows the
    /// same mute button WhatsApp's own does.
    /// </summary>
    public bool IsAudioSticker { get; init; }

    /// <summary>A TGS/Lottie sticker: the original file can be resent, but this build has no renderer.</summary>
    public bool IsLottieSticker { get; set; }

    /// <summary>
    /// The track a sticker with sound carries: its own file, downloaded beside the sticker. Null
    /// until it arrives, which is when the mute button starts playing something.
    /// </summary>
    public string? StickerAudio
    {
        get => _stickerAudio;
        set
        {
            if (!Set(ref _stickerAudio, value)) return;
            if (value is not null) StickerAudioMissing = false;   // it arrived, after all
            Raise(nameof(HasStickerAudio));
        }
    }

    private string? _stickerAudio;
    public bool HasStickerAudio => _stickerAudio is not null;

    /// <summary>
    /// The phone said this sticker carries a track, but this PC has none to play: a message stored
    /// before the track was read out of it wears the mark with no file behind it, so asking the
    /// store for the sound answers "no attachment" (see MainViewModel's media failure handler).
    /// The mark stays where WhatsApp puts it and says so — a warning, and a press that explains —
    /// rather than a switch that does nothing and looks like the sticker's own fault.
    /// </summary>
    public bool StickerAudioMissing { get => _stickerAudioMissing; set => Set(ref _stickerAudioMissing, value); }

    private bool _stickerAudioMissing;

    /// <summary>
    /// A sticker's sound is filed by the core under the message's id plus this suffix, because an
    /// attachment row holds one file; the two strings have to agree.
    /// </summary>
    public const string SoundSuffix = "#sound";

    public string SoundId => Id + SoundSuffix;

    // A call's card (Kind Call): Text is its heading ("Video call", "Missed voice call").
    public bool CallVideo { get; init; }
    /// <summary>A call that rang here and wasn't answered: its icon is red.</summary>
    public bool CallMissed { get; init; }
    /// <summary>Under the heading: "21 seconds", "No answer", "Declined".</summary>
    public string CallDetail { get; init; } = "";
    public string CallGlyph => CallVideo ? Helpers.Glyphs.Video : Helpers.Glyphs.Phone;
    public bool IsVideoNote { get; set; }
    /// <summary>Length on the video pill; none for GIFs (they just loop, like WhatsApp).</summary>
    public string DurationLabel => Seconds > 0 && !IsGif ? Helpers.Format.Duration(TimeSpan.FromSeconds(Seconds)) : "";

    /// <summary>Locations (the map snapshot is <see cref="Thumb"/>).</summary>
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public string PlaceName { get; set; } = "";
    public string PlaceAddress { get; set; } = "";
    public bool IsLiveLocation { get; set; }
    public bool HasPlaceAddress => PlaceAddress.Length > 0;
    /// <summary>A named place: name and address go under the map (a plain pin is just the map).</summary>
    public bool HasPlaceText => PlaceName.Length > 0 || PlaceAddress.Length > 0;
    public string PlaceTitle => PlaceName.Length > 0 ? PlaceName
                             : IsLiveLocation ? Helpers.Loc.T("text.liveLocation")
                             : Text.Length > 0 ? Text
                             : Helpers.Loc.T("text.location");

    /// <summary>Shared contacts.</summary>
    public IReadOnlyList<ContactCard> Contacts { get; set; } = [];
    public string ContactTitle => Contacts.Count switch
    {
        0 => Text,
        1 => Contacts[0].Name,
        2 => Helpers.Loc.T("text.contactAndOneOther", Contacts[0].Name),
        var n => Helpers.Loc.T("text.contactAndOthers", Contacts[0].Name, n - 1),
    };
    public string ContactSubtitle => Contacts.Count == 1 ? Contacts[0].Phone : "";
    public bool HasContactPhone => Contacts.Any(c => c.Phones.Count > 0);

    /// <summary>Polls: options with their votes (yours and everyone's, synced with the phone).</summary>
    private IReadOnlyList<PollOption> _pollOptions = [];
    public IReadOnlyList<PollOption> PollOptions
    {
        get => _pollOptions;
        set { _pollOptions = value; Raise(nameof(PollOptions)); Raise(nameof(HasVotes)); }
    }
    public bool PollMulti { get; set; }
    /// <summary>The poll hides who voted: the counts show, the names do not.</summary>
    public bool PollHideVoters { get; set; }
    public string PollHint => Helpers.Loc.T(PollMulti ? "text.selectOneOrMore" : "text.selectOne");
    public bool HasVotes => PollOptions.Any(o => o.Count > 0);

    /// <summary>Link preview card on a text message.</summary>
    public string LinkUrl { get; set; } = "";
    public string LinkTitle { get; set; } = "";
    public string LinkDescription { get; set; } = "";
    public bool HasLink => LinkUrl.Length > 0;
    public bool HasLinkDescription => LinkDescription.Length > 0;
    public string LinkHost => Uri.TryCreate(LinkUrl.Contains("://") ? LinkUrl : "https://" + LinkUrl, UriKind.Absolute, out var u) ? u.Host : LinkUrl;

    /// <summary>Documents: page count (PDFs), when the sender's app said.</summary>
    public int Pages { get; set; }
    public string FileInfo => Pages switch
    {
        <= 0 => FileDetails,
        1 => $"{FileDetails} · 1 page",
        var n => $"{FileDetails} · {n} pages",
    };

    /// <summary>On-screen size for images/stickers, keeping the original proportions.</summary>
    public double MediaWidth { get; init; } = 300;
    public double MediaHeight { get; init; } = 200;

    /// <summary>Voice notes: length and 64 amplitude samples (0-100).</summary>
    public int Seconds { get; init; }
    public int[] Waveform { get; init; } = [];

    // ───── Replies: the quoted message, shown on top of the bubble ─────

    public string ReplyId { get; init; } = "";
    public string ReplyName { get; init; } = "";
    public string ReplyPreview { get; init; } = "";
    public string ReplyGlyph { get; init; } = "";
    /// <summary>The quoted photo's/video's preview (base64), shown at the quote's right.</summary>
    public string? ReplyThumb { get; init; }
    public bool ReplyFromMe { get; init; }
    public bool HasReply => ReplyId.Length > 0;

    // File messages
    public string FileName { get; init; } = "";
    public string FileDetails { get; init; } = "";

    public bool HasText => Text.Length > 0;

    /// <summary>Deleted for everyone: shows "This message was deleted" in italics.</summary>
    public bool IsDeleted { get; init; }

    /// <summary>
    /// A one-time (view-once) message: WhatsApp gives its content to the phone alone, so the row
    /// here is the app saying so rather than the sender's words. It reads a little faint and takes
    /// no clicks, the way the app treats something it is only reporting (MainWindow.xaml, Text).
    /// </summary>
    public bool IsViewOnce { get; init; }

    private IReadOnlyList<Message>? _albumItems;

    /// <summary>An album (photos and videos sent together): its items, oldest first. Null otherwise.</summary>
    public IReadOnlyList<Message>? AlbumItems { get => _albumItems; set => Set(ref _albumItems, value); }

    /// <summary>The "N unread messages" band (a DateDivider, so everything that skips dividers skips it).</summary>
    public bool IsUnreadDivider { get; init; }
    public bool Starred { get; init; }
    public bool Edited { get; init; }

    /// <summary>Times forwarded (0: not forwarded). WhatsApp says "Forwarded many times" from 5 on.</summary>
    public int Forwarded { get; init; }
    public bool IsForwarded => Forwarded > 0;
    public string ForwardedText => Helpers.Loc.T(Forwarded >= 5 ? "text.forwardedManyTimes" : "text.forwarded");

    private bool _isSelected;
    private bool _selecting;
    /// <summary>Picked in select mode (the row is tinted and its circle ticked).</summary>
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }

    private bool _isLinkHovered;
    /// <summary>The pointer is over its link's card, which darkens (or lightens) to say it's a link.</summary>
    public bool IsLinkHovered { get => _isLinkHovered; set => Set(ref _isLinkHovered, value); }
    /// <summary>Select mode is on: every message shows its circle.</summary>
    public bool Selecting { get => _selecting; set => Set(ref _selecting, value); }
    /// <summary>
    /// A notice about disappearing messages: it opens with the timer's icon and ends in a link to
    /// that page (which is `NoticeLink`). Said once, when the row is made.
    /// </summary>
    public bool IsTimerNotice { get; init; }
    /// <summary>The link at the end of a timer notice, which opens Disappearing messages.</summary>
    public string NoticeLink { get; init; } = "";

    /// <summary>An incoming group message: its bubbles sit clear of the sender's circle.</summary>
    public bool ShowSender => !IsOutgoing && SenderName.Length > 0;

    /// <summary>Who wrote it: the first bubble of a run says so, the rest of the run needn't.</summary>
    public bool ShowSenderName => ShowSender && StartsRun;

    /// <summary>Something above the content: the sender's name or "Forwarded".</summary>
    public bool HasHeader => ShowSender || IsForwarded;

    /// <summary>
    /// One of those is actually written over the content — a run only puts the name on its first
    /// bubble, and the quote's room above depends on what is drawn there (Helpers/Ui.QuoteMargin).
    /// </summary>
    public bool ShowsHeader => ShowSenderName || IsForwarded;

    /// <summary>
    /// Invisible run appended to the text so the last line leaves room for the time/ticks overlay.
    /// Must end in a non-whitespace character: trailing spaces take no width at a line end.
    /// </summary>
    public string TimeSpacer => "  " + (Starred ? "__ " : "") + (Edited ? "  Edited " : "") + Time + (IsOutgoing ? " ___" : "");
}

public sealed class Chat : Observable
{
    private string _name = "";
    private string _preview = "";
    private string _previewGlyph = "";
    private string _time = "";
    private int _unread;
    private bool _isPinned;
    private Delivery _lastDelivery;
    private string? _avatarPath;

    /// <summary>Cached profile picture on disk; initials are shown while null.</summary>
    public string? AvatarPath { get => _avatarPath; set => Set(ref _avatarPath, value); }

    /// <summary>WhatsApp JID for live chats; empty for sample data.</summary>
    public string Id { get; init; } = "";
    public bool IsGroup { get; init; }
    /// <summary>A channel shown in the conversation pane: read-only, its posts in place of messages.</summary>
    public bool IsChannel { get; init; }
    private string _status = "", _typing = "";

    /// <summary>1:1: "online" or "last seen …" (when they share it). Groups: who's in it.</summary>
    public string Status
    {
        get => _status;
        set { if (Set(ref _status, value)) { Raise(nameof(HeaderStatus)); Raise(nameof(HasStatusText)); } }
    }

    public bool HasStatusText => _status.Length > 0;

    /// <summary>"typing…", "recording audio…", "Sara is typing…"; empty when nobody is.</summary>
    public string TypingText
    {
        get => _typing;
        set
        {
            if (!Set(ref _typing, value)) return;
            Raise(nameof(IsTyping));
            Raise(nameof(ShowTypingAvatar));
            Raise(nameof(HeaderStatus));
            Raise(nameof(PreviewHidden));
            Raise(nameof(ShowDraft));
        }
    }

    public bool IsTyping
    {
        get => _typing.Length > 0;
        init => _typing = value ? "typing…" : "";
    }

    private string _typingWho = "", _typingSender = "";

    /// <summary>Groups: the name of whoever is typing, for the circle beside their bubble.</summary>
    public string TypingWho
    {
        get => _typingWho;
        set => Set(ref _typingWho, value);
    }

    /// <summary>Their id, so their picture can be filled in when it arrives.</summary>
    public string TypingSender
    {
        get => _typingSender;
        set => Set(ref _typingSender, value);
    }

    private string? _typingAvatar;

    /// <summary>Their profile picture; the initials of their name show until it loads (or if there's none).</summary>
    public string? TypingAvatar
    {
        get => _typingAvatar;
        set => Set(ref _typingAvatar, value);
    }

    /// <summary>
    /// The circle beside the typing bubble, as beside the first bubble of a group's run: whoever is
    /// typing is shown by their face, and the column moves in to make room for it.
    /// </summary>
    public bool ShowTypingAvatar => IsGroup && IsTyping;

    private string _draft = "";

    /// <summary>Text left unsent in the composer when you opened another chat (cleared when you come back).</summary>
    public string Draft
    {
        get => _draft;
        set
        {
            if (!Set(ref _draft, value)) return;
            Raise(nameof(HasDraft));
            Raise(nameof(DraftLine));
            Raise(nameof(PreviewHidden));
            Raise(nameof(ShowDraft));
        }
    }

    public bool HasDraft => _draft.Trim().Length > 0;
    public string DraftLine => _draft.Trim().ReplaceLineEndings(" ");
    /// <summary>The chat list's last-message line gives way to "typing…" or "Draft: …".</summary>
    public bool PreviewHidden => IsTyping || HasDraft;
    public bool ShowDraft => HasDraft && !IsTyping;

    /// <summary>Under the name in the chat header: typing beats online / last seen.</summary>
    public string HeaderStatus => IsTyping ? _typing : _status;
    public bool HasMention { get; init; }
    public bool HasStatus { get; init; }   // unseen status update: green ring around the avatar
    public DateTime LastActivity { get; set; }

    private bool _isMuted, _isArchived, _isBlocked, _isSaved, _isFavourite;
    private IReadOnlyList<Services.PinnedDto> _pins = [];
    private int _pinIndex;
    public bool IsMuted { get => _isMuted; set => Set(ref _isMuted, value); }
    public bool IsArchived { get => _isArchived; set => Set(ref _isArchived, value); }
    public bool IsBlocked { get => _isBlocked; set => Set(ref _isBlocked, value); }
    /// <summary>In your contacts (1:1 chats); unsaved numbers offer "Add to contacts".</summary>
    public bool IsSaved { get => _isSaved; set => Set(ref _isSaved, value); }
    /// <summary>Favourites are kept on this PC (ui.json).</summary>
    public bool IsFavourite { get => _isFavourite; set => Set(ref _isFavourite, value); }

    private string _pushName = "";
    /// <summary>The name they gave themselves; Contact info shows it as "~name" under the number.</summary>
    public string PushName
    {
        get => _pushName;
        set { if (Set(ref _pushName, value)) Raise(nameof(PushNameLine)); }
    }
    public string PushNameLine => _pushName.Length > 0 && _pushName != Name ? "~" + _pushName : "";

    /// <summary>1:1 chats: the number split for the New contact form ("GB", "+44", "20 7946 0123").</summary>
    public string PhoneRegion { get; set; } = "";
    public string PhoneCode { get; set; } = "";
    public string PhoneNational { get; set; } = "";

    /// <summary>Pinned messages (up to four, newest pin first), shown one at a time in the banner.</summary>
    public IReadOnlyList<Services.PinnedDto> Pins
    {
        get => _pins;
        set
        {
            var shown = PinnedMessageId;
            _pins = value;
            // Keep showing the same pin when the list changes around it.
            var at = _pins.ToList().FindIndex(p => p.Id == shown);
            _pinIndex = at >= 0 ? at : 0;
            RaisePins();
        }
    }

    /// <summary>Which pin the banner shows (clicking it goes to that message, then to the next pin).</summary>
    public int PinIndex
    {
        get => _pinIndex;
        set { _pinIndex = _pins.Count == 0 ? 0 : ((value % _pins.Count) + _pins.Count) % _pins.Count; RaisePins(); }
    }

    private void RaisePins()
    {
        Raise(nameof(Pins));
        Raise(nameof(PinIndex));
        Raise(nameof(PinnedMessageId));
        Raise(nameof(PinnedMessagePreview));
        Raise(nameof(HasPinnedMessage));
    }

    public string PinnedMessageId => _pins.Count > 0 ? _pins[_pinIndex].Id : "";

    /// <summary>
    /// What the pinned message says, in the user's language: the core sends the line with the kind
    /// it is and whether that line is a label, and a label ("Photo", "Voice call") is ours to word.
    /// </summary>
    public string PinnedMessagePreview
    {
        get
        {
            if (_pins.Count == 0) return "";
            return Helpers.Format.PreviewLine(_pins[_pinIndex].Preview);
        }
    }
    public bool HasPinnedMessage => _pins.Count > 0;
    public bool HasPin(string messageId) => _pins.Any(p => p.Id == messageId);

    /// <summary>When the chat was pinned (Unix seconds): the newest pin sits on top.</summary>
    public long PinnedAt { get; set; }

    /// <summary>True once this chat's history has been fetched from the core.</summary>
    public bool MessagesLoaded { get; set; }

    /// <summary>Incremented when this view takes ownership of a new history request generation.</summary>
    public ulong HistoryGeneration { get; set; }

    /// <summary>Unread count when the chat was opened: where the "unread messages" band goes.</summary>
    public int UnreadMark { get; set; }

    private bool _historyComplete;

    /// <summary>Nothing older exists on this device or the phone: the conversation's start is on screen.</summary>
    public bool HistoryComplete { get => _historyComplete; set { if (Set(ref _historyComplete, value)) Raise(nameof(ShowEncryptionNote)); } }

    /// <summary>The "end-to-end encrypted" note at the top of a chat's history (a channel isn't encrypted, and has none).</summary>
    public bool ShowEncryptionNote => _historyComplete && !IsChannel;

    private Services.GroupInfoDto? _groupInfo;

    /// <summary>A group's details from WhatsApp (null until they arrive).</summary>
    public Services.GroupInfoDto? GroupInfo
    {
        get => _groupInfo;
        set
        {
            _groupInfo = value;
            Raise(nameof(GroupInfo));
            Raise(nameof(GroupLine));
            Raise(nameof(GroupIntroLine));
            Raise(nameof(GroupDescription));
            Raise(nameof(GroupIntroDescription));
        }
    }

    /// <summary>"Group · 12 members" under the name in Group info.</summary>
    public string GroupLine => _groupInfo is { } g
        ? $"{Helpers.Loc.T("text.group")} · {Members(g.Members)}"
        : Helpers.Loc.T("text.group");

    /// <summary>Under the name in Contact info: how big the group is, or a person's number.</summary>
    public string InfoLine
    {
        get
        {
            if (IsGroup) return GroupLine;
            var number = $"{PhoneCode} {PhoneNational}".Trim();
            return number == Name ? "" : number;   // a number nobody has named yet is already the title
        }
    }

    /// <summary>"12 members · 3 contacts · Created today by Abdullah" on the card a group starts with.</summary>
    public string GroupIntroLine
    {
        get
        {
            if (_groupInfo is not { } g) return "";
            var parts = new List<string> { Members(g.Members) };
            if (g.Contacts > 0) parts.Add(Contacts(g.Contacts));
            if (g.Created > 0)
            {
                var when = DateTimeOffset.FromUnixTimeSeconds(g.Created).LocalDateTime;
                var day = when.Date == DateTime.Today ? Helpers.Loc.T("text.dayToday")
                        : when.Date == DateTime.Today.AddDays(-1) ? Helpers.Loc.T("text.dayYesterday")
                        : Helpers.Loc.T("text.dayOn", Helpers.Format.Date(when));
                var who = Helpers.Format.Name(g.Creator);
                parts.Add(who.Length > 0
                    ? Helpers.Loc.T("text.createdBy", day, who)
                    : Helpers.Loc.T("text.createdOn", day));
            }
            return string.Join(" · ", parts);
        }
    }

    public string GroupDescription => _groupInfo?.Description ?? "";
    public string GroupIntroDescription => GroupDescription.Length > 0
        ? GroupDescription
        : Helpers.Loc.T("text.addDescription");

    /// <summary>"1 membro", "12 membros": a count's noun is the user's, and so is whether it turns plural.</summary>
    private static string Members(int n) =>
        n == 1 ? Helpers.Loc.T("text.oneMember") : Helpers.Loc.T("text.members", n);

    private static string Contacts(int n) =>
        n == 1 ? Helpers.Loc.T("text.oneContact") : Helpers.Loc.T("text.contactCount", n);

    /// <summary>After an unanswered request for older messages, wait before asking the phone again.</summary>
    public DateTime RetryOlderAfter { get; set; }

    /// <summary>Times the request was repeated by itself since the chat was opened, and whether one is waiting its turn.</summary>
    public int OlderRetries { get; set; }
    public bool OlderRetryQueued { get; set; }

    private bool _loadingOlder;
    /// <summary>Waiting for older messages (spinner at the top of the conversation).</summary>
    public bool LoadingOlder { get => _loadingOlder; set => Set(ref _loadingOlder, value); }

    /// <summary>The conversation's rows: a page goes in at once, with one notification.</summary>
    public RangeCollection<Message> Messages { get; } = new();

    public required string Name
    {
        get => _name;
        set { if (Set(ref _name, value)) Raise(nameof(PushNameLine)); }
    }
    public string Preview { get => _preview; set => Set(ref _preview, value); }

    private string _previewSender = "";
    /// <summary>Groups: "Maya:" before the preview (kept apart so developer mode can blur it).</summary>
    public string PreviewSender { get => _previewSender; set => Set(ref _previewSender, value); }
    public string PreviewGlyph { get => _previewGlyph; set => Set(ref _previewGlyph, value); }   // e.g. a camera icon before the preview
    public string Time { get => _time; set => Set(ref _time, value); }
    public bool IsPinned { get => _isPinned; set => Set(ref _isPinned, value); }

    public int Unread
    {
        get => _unread;
        set { if (Set(ref _unread, value)) { Raise(nameof(HasUnread)); Raise(nameof(ShowUnreadCount)); Raise(nameof(ShowUnreadDot)); } }
    }

    private bool _markedUnread;

    /// <summary>"Mark as unread" with nothing actually unread: a green dot, no number, like the phone.</summary>
    public bool MarkedUnread
    {
        get => _markedUnread;
        set { if (Set(ref _markedUnread, value)) { Raise(nameof(HasUnread)); Raise(nameof(ShowUnreadCount)); Raise(nameof(ShowUnreadDot)); } }
    }

    public bool ShowUnreadCount => Unread > 0;
    public bool ShowUnreadDot => MarkedUnread && Unread == 0;

    private int _ephemeral;

    /// <summary>Disappearing messages: seconds until new messages go (0 off).</summary>
    public int Ephemeral
    {
        get => _ephemeral;
        set { if (Set(ref _ephemeral, value)) { Raise(nameof(HasEphemeral)); Raise(nameof(EphemeralText)); } }
    }

    public bool HasEphemeral => _ephemeral > 0;
    public string EphemeralText => Helpers.Format.EphemeralText(_ephemeral);

    /// <summary>Delivery state of the last message, when it was outgoing.</summary>
    public Delivery LastDelivery { get => _lastDelivery; set => Set(ref _lastDelivery, value); }

    public bool HasUnread => Unread > 0 || MarkedUnread;
}
