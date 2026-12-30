using System.Collections.ObjectModel;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WhatsAppNative.Helpers;
using WhatsAppNative.Models;
using WhatsAppNative.Services;

namespace WhatsAppNative.ViewModels;

public enum ConnectionState { Sample, Starting, Qr, Connecting, Syncing, Connected, LoggedOut, Error }

public sealed partial class MainViewModel : Observable
{
    private readonly CoreClient? _core;
    private readonly List<Chat> _allChats = new();
    private readonly Dictionary<string, Chat> _byId = new();
    private sealed record HistoryRequest(
        string Id, Chat Chat, ulong Generation, string Kind, string Insertion, string View,
        string AnchorId, long AnchorTs, string? TargetId);
    private readonly Dictionary<string, HistoryRequest> _historyRequests = new();
    private Chat? _selectedChat;
    private string _searchText = "";
    private ConnectionState _state;
    private string? _statusDetail;
    private ImageSource? _qrImage;
    private int _historyPageCount = 50;
    private TimeSpan _historyTimeout = TimeSpan.FromSeconds(10);

    public ObservableCollection<Chat> Chats { get; } = new();

    /// <summary>Raised when the open conversation got new messages (scroll to the end).</summary>
    public event Action? ConversationChanged;

    /// <summary>A new message landed in the open chat (the window follows it only if you're at the bottom).</summary>
    public event Action<Message>? MessageArrived;

    /// <summary>A message someone sent you arrived (the window decides whether to notify).</summary>
    public event Action<Chat, Message>? IncomingMessage;

    /// <summary>Sample data (no core) when <paramref name="core"/> is null.</summary>
    public MainViewModel(CoreClient? core)
    {
        _core = core;
        if (core is null)
        {
            _state = ConnectionState.Sample;
            foreach (var chat in SampleData.Create())
            {
                Track(chat);
                UpdateRuns(chat);   // tails, as a loaded live chat gets
            }
            SyncVisible();
            SelectedChat = _allChats.First(c => c.Name == "Alice Whitman");
            return;
        }

        _state = ConnectionState.Starting;
        core.StatusChanged += OnStatus;
        core.HistoryConfigReceived += (count, timeoutMs) =>
        {
            _historyPageCount = (int)Math.Clamp(count, 1U, 500U);
            _historyTimeout = TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 1000UL, 120000UL));
        };
        core.QrReceived += OnQr;
        core.ChatsReceived += OnChats;
        core.ChatReceived += dto => { Upsert(dto); Reorder(); SyncVisible(); };
        core.MessagesReceived += OnMessages;
        core.MessageReceived += OnMessage;
        core.OlderMessagesReceived += OnOlderMessages;
        core.HistoryPageReceived += OnHistoryPage;
        core.AvatarReceived += OnAvatar;
        core.ExportLinesReceived += OnExportLines;
        // A sticker with sound arrives as two files: the sticker, then its track, filed under the
        // message's id with a suffix so neither can take the other's place. The track has no row
        // of its own to fail on, so a failure there just leaves the button without sound.
        core.MediaReceived += (chatId, messageId, path) =>
        {
            if (messageId.EndsWith(Message.SoundSuffix))
            {
                if (Find(chatId, messageId[..^Message.SoundSuffix.Length]) is { } voiced) voiced.StickerAudio = path;
                return;
            }
            if (Find(chatId, messageId) is { } m)
            {
                m.MediaPath = path;
                m.MediaFailed = false;
                m.MediaFailureReason = null;
            }
        };
        core.MediaFailed += (chatId, messageId, reason) =>
        {
            if (messageId.EndsWith(Message.SoundSuffix))
            {
                // "No attachment" is the store saying it has no row for this track at all, which
                // is permanent: the message was stored before the track was read out of it, and a
                // row is never written for a message afterwards. The sticker keeps its mark from
                // the wrapper, so the button is taken away instead of left pressing into nothing.
                // Any other reason (offline, a link that expired) may yet succeed on the next open.
                if (reason == "no attachment"
                    && Find(chatId, messageId[..^Message.SoundSuffix.Length]) is { } trackless)
                    trackless.StickerAudioMissing = true;
                return;
            }
            if (Find(chatId, messageId) is { } m)
            {
                m.MediaFailed = true;
                m.MediaFailureReason = reason;
            }
        };
        core.ChatMediaReceived += OnChatMedia;
        WireStatuses(core);
        WireChannels(core);
        core.ContactsReceived += contacts => ContactsLoaded?.Invoke(contacts);
        core.CallChanged += call => CallChanged?.Invoke(call);
        core.CallsReceived += calls => { CallLog = calls; CountMissedCalls(); CallsChanged?.Invoke(); };
        core.CallLinkReceived += (url, video) => CallLinkReceived?.Invoke(url, video);
        core.FavouritesReceived += OnFavourites;
        core.CallAudio += (data, opus) => CallAudio?.Invoke(data, opus);
        core.CallVideo += (unit, key, rotation) => CallVideo?.Invoke(unit, key, rotation);
        core.CallVideoState += state => CallVideoState?.Invoke(state);
        core.CallPeople += (names, waiting) => CallPeople?.Invoke(names, waiting);
        core.GroupInfoReceived += (chatId, info) => { if (_byId.TryGetValue(chatId, out var group)) group.GroupInfo = info; };
        core.Sent += OnSent;
        core.SendFailed += (chatId, tempId, _) => { if (Find(chatId, tempId) is { } m) { m.IsUploading = false; m.Delivery = Delivery.Failed; } };
        core.ReceiptReceived += OnReceipt;
        HookActions(core);
        core.ReactionsReceived += (chatId, messageId, all, mine) =>
        {
            if (Find(chatId, messageId) is not { } m) return;
            m.Reactions = all;
            m.MyReaction = mine ?? "";
        };
    }

    // ───────────── Attachments ─────────────

    private Message? Find(string chatId, string messageId) =>
        (_byId.TryGetValue(chatId, out var chat) ? Everything(chat).FirstOrDefault(m => m.Id == messageId) : null)
        ?? _gallery.GetValueOrDefault((chatId, messageId));

    /// <summary>A chat's messages with albums opened up into their items.</summary>
    public static IEnumerable<Message> Everything(Chat chat) =>
        chat.Messages.SelectMany(m => m.AlbumItems ?? (Message[])[m]);

    /// <summary>The oldest real wire key; album rows and local `notice-` rows are not phone anchors.</summary>
    private static Message? OldestMessage(Chat chat) =>
        Everything(chat).FirstOrDefault(message => message.Kind != MessageKind.DateDivider && !message.Id.StartsWith("notice-"));

    private static HashSet<string> MessageIds(Chat chat) =>
        Everything(chat).Select(message => message.Id).ToHashSet();

    /// <summary>
    /// Auto-downloads pictures, stickers and voice notes for messages now on screen, like
    /// WhatsApp on Wi-Fi. The core serves the latest request first, so sending oldest to
    /// newest gets the bottom of the chat first. Downloaded files come straight from the cache.
    /// </summary>
    private void RequestMedia(Chat chat, IEnumerable<Message> messages)
    {
        if (_core is null) return;
        foreach (var m in messages.SelectMany(m => m.AlbumItems ?? (Message[])[m]))
        {
            if (m.HasMedia && m.MediaPath is null && !m.MediaFailed && m.AutoDownloads)
                _core.DownloadMedia(chat.Id, m.Id);
            // The track a sticker with sound carries comes with it, so asking for the sticker asks
            // for both and the mute button has something to play by the time it is drawn. A track
            // the store has no row for is not asked for again: that answer doesn't change.
            if (m.IsAudioSticker && !m.StickerAudioMissing && m.StickerAudio is null) _core.DownloadMedia(chat.Id, m.SoundId);
        }
    }

    /// <summary>Downloads an attachment that doesn't download by itself (videos, documents), in the open chat.</summary>
    public void Download(Message message)
    {
        if (_core is null || _selectedChat is null || !message.HasMedia || message.MediaPath is not null) return;
        message.MediaFailed = false;
        message.MediaFailureReason = null;
        message.DownloadRequested = true;
        _core.DownloadMedia(_selectedChat.Id, message.Id);
    }

    /// <summary>A chat was opened for you (a number from a contact card): the window selects it in the list.</summary>
    public event Action<Chat>? ChatOpened;

    /// <summary>Starts (or opens) the chat with a number you've never messaged; the core checks it's on WhatsApp.</summary>
    public void OpenNumber(string phone)
    {
        if (FindChatByPhone(phone) is { } chat)
        {
            SelectedChat = chat;
            ChatOpened?.Invoke(chat);
            return;
        }
        if (_core is null) Toast?.Invoke(false, Helpers.Loc.T("text.newChatsNeedYourPhoneLinked"));
        else _core.OpenNumber(phone);
    }

    /// <summary>
    /// Tap an option: one-choice polls switch to it (or take the vote back if it was yours),
    /// several-choice polls toggle it. Sent at once, like WhatsApp, and shown at once; the
    /// core's echo confirms or corrects it.
    /// </summary>
    public void VotePoll(PollOption option)
    {
        var poll = option.Owner;
        var mine = poll.PollOptions.Where(o => o.Selected).Select(o => o.Name).ToList();
        List<string> next = poll.PollMulti
            ? option.Selected ? mine.Where(n => n != option.Name).ToList() : [.. mine, option.Name]
            : option.Selected ? [] : [option.Name];
        if (_core is not null && _selectedChat is not null)
        {
            _core.VotePoll(_selectedChat.Id, poll.Id, next);
            // Apply the vote at once on the same object (the reactions pattern), so the tick and
            // the counts move without waiting for the core's echo. "self" is the core's sentinel
            // for you (Format.Name turns it into the user's word).
            var names = poll.PollOptions.Select(o => o.Name).ToList();
            var voters = new Dictionary<string, List<string>>();
            foreach (var o in poll.PollOptions)
                voters[o.Name] = o.Voters.Where(v => v != "self").Concat(next.Contains(o.Name) ? (string[])["self"] : []).ToList();
            poll.PollOptions = Format.PollOptions(poll, names, voters, next.ToHashSet());
            return;
        }
        // Sample mode: answer the way the core does (an updated message swapped in place).
        if (_allChats.FirstOrDefault(c => c.Messages.Contains(poll)) is not { } chat) return;
        var votes = poll.PollOptions.Select(o => new
        {
            name = o.Name,
            voters = o.Voters.Where(v => v != "You").Concat(next.Contains(o.Name) ? (string[])["You"] : []).ToArray(),
        });
        var extra = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            options = poll.PollOptions.Select(o => o.Name).ToArray(),
            multi = poll.PollMulti,
            votes,
            mine = next,
        });
        ApplyUpdate(chat, new MessageDto(poll.Id, poll.IsOutgoing, "", poll.SenderName, poll.UnixTs, "poll", poll.Text, null, 3,
                                         null, null, [.. poll.Reactions], poll.MyReaction, poll.Starred, poll.Edited, null, extra));
    }

    /// <summary>The 1:1 chat with this phone number (any format: "+44 20 7946 0123", "442079460123"...).</summary>
    public Chat? FindChatByPhone(string phone)
    {
        var digits = new string(phone.Where(char.IsDigit).ToArray());
        if (digits.Length < 6) return null;
        return _allChats.FirstOrDefault(c => !c.IsGroup &&
            (c.Id.StartsWith(digits + "@", StringComparison.Ordinal)
             || new string((c.PhoneCode + c.PhoneNational).Where(char.IsDigit).ToArray()) == digits));
    }

    /// <summary>Tries a failed attachment download again (for the open chat).</summary>
    public void RetryDownload(Message message)
    {
        if (_core is null || _selectedChat is null || !message.HasMedia) return;
        message.MediaFailed = false;   // back to the loading spinner
        message.MediaFailureReason = null;
        message.DownloadRequested = true;
        _core.DownloadMedia(_selectedChat.Id, message.Id, force: true);
    }

    private static string NewRequestId() => Guid.NewGuid().ToString("N");

    /// <summary>Cancels every request owned by this chat object and starts a new view generation.</summary>
    private void NextHistoryGeneration(Chat chat)
    {
        CancelHistoryRequests(chat);
        chat.HistoryGeneration = unchecked(chat.HistoryGeneration + 1);
    }

    private void CancelHistoryRequests(Chat chat)
    {
        foreach (var request in _historyRequests.Values.Where(request => ReferenceEquals(request.Chat, chat)).ToList())
        {
            _historyRequests.Remove(request.Id);
            _core?.CancelHistory(request.Id);
        }
        chat.LoadingOlder = false;
    }

    /// <summary>Connection loss invalidates delayed callbacks and retries even if a core event was lost.</summary>
    private void RetireHistoryRequests()
    {
        foreach (var chat in _byId.Values.Distinct().ToList())
        {
            // InitialPage is answered from the local store and needs no connection. Keep its
            // generation intact; Connected re-opens any unloaded chat whose answer was lost.
            if (_historyRequests.Values.Any(request => ReferenceEquals(request.Chat, chat) && request.Kind == "initialPage"))
                continue;
            NextHistoryGeneration(chat);
        }
    }

    private HistoryRequest BeginHistoryRequest(Chat chat, string kind, string insertion, string view,
                                               string anchorId = "", long anchorTs = 0, string? targetId = null)
    {
        var request = new HistoryRequest(NewRequestId(), chat, chat.HistoryGeneration, kind, insertion, view,
                                         anchorId, anchorTs, targetId);
        _historyRequests.Add(request.Id, request);
        return request;
    }

    private bool HasPendingConversationHistory(Chat chat) =>
        _historyRequests.Values.Any(request => ReferenceEquals(request.Chat, chat) && request.View == "conversation");

    private bool IsCurrent(HistoryRequest request, Chat chat) =>
        _historyRequests.TryGetValue(request.Id, out var current)
        && ReferenceEquals(current, request)
        && ReferenceEquals(request.Chat, chat)
        && request.Generation == chat.HistoryGeneration
        && _byId.TryGetValue(chat.Id, out var tracked)
        && ReferenceEquals(tracked, chat);

    private bool TryOwnPage(HistoryPageEvent page, out HistoryRequest request, out Chat chat)
    {
        request = null!;
        chat = null!;
        if (!_historyRequests.TryGetValue(page.RequestId, out var ownedRequest)
            || !_byId.TryGetValue(page.ChatId, out var ownedChat)
            || !ReferenceEquals(ownedRequest.Chat, ownedChat)
            || ownedRequest.Chat.Id != page.ChatId
            || ownedRequest.Generation != page.Generation
            || ownedChat.HistoryGeneration != page.Generation
            || ownedRequest.Kind != page.Kind
            || ownedRequest.Insertion != page.Insertion
            || ownedRequest.View != page.View)
            return false;
        request = ownedRequest;
        chat = ownedChat;
        return true;
    }

    private bool CompleteHistoryRequest(HistoryRequest request)
    {
        if (!_historyRequests.TryGetValue(request.Id, out var current) || !ReferenceEquals(current, request)) return false;
        _historyRequests.Remove(request.Id);
        return true;
    }

    private static bool AnchorStillCurrent(HistoryRequest request, Chat chat)
    {
        var oldest = OldestMessage(chat);
        return oldest is not null && oldest.Id == request.AnchorId && oldest.UnixTs == request.AnchorTs;
    }

    /// <summary>
    /// Messages saved before media support lack download details (they show as "📷 Photo"), and
    /// older locations, contacts, polls and videos lack their map, numbers, options or preview.
    /// Asks the phone to resend them: each request covers the AB-configured messages before its anchor,
    /// the message just after a missing one. <paramref name="after"/> is the message that
    /// follows this batch in the chat (for older pages). Upgraded messages come back one by
    /// one as updates.
    /// </summary>
    private void BackfillIfNeeded(Chat chat, IReadOnlyList<MessageDto> batch, string? after = null)
    {
        if (_core is null) return;
        for (var i = batch.Count - 1; i >= 0; i--)
        {
            var d = batch[i];
            var noDownload = d.Media is null && d.Kind is "image" or "voice" or "audio" or "sticker" or "video" or "gif" or "document";
            var noDetails = d.Extra is null && d.Thumb is null && d.Kind is "location" or "contact" or "poll" or "video" or "gif";
            if (!noDownload && !noDetails) continue;
            var anchor = i + 1 < batch.Count ? batch[i + 1].Id : after;
            var request = BeginHistoryRequest(chat, "mediaBackfill", "storeOnly", "media", anchor ?? "");
            _core.BackfillMedia(chat.Id, anchor, request.Id, request.Generation);
            i -= _historyPageCount - 1;   // the rest of that AB-sized window comes with the same answer
        }
    }

    // ───────────── Profile pictures ─────────────

    private static readonly Uri ProfilePlaceholder = new("ms-appx:///Assets/ProfilePlaceholder.png");
    private static readonly ImageSource Placeholder = new BitmapImage(ProfilePlaceholder);
    private ImageSource _profileIcon = Placeholder;
    private bool _hideProfilePhoto;

    /// <summary>Your own picture, round-cropped for the rail (placeholder until known, or in developer mode).</summary>
    public ImageSource ProfileIcon
    {
        get => _hideProfilePhoto ? Placeholder : _profileIcon;
        private set { _profileIcon = value; Raise(nameof(ProfileIcon)); }
    }

    /// <summary>Developer mode: the rail shows the placeholder instead of your photo.</summary>
    public bool HideProfilePhoto
    {
        get => _hideProfilePhoto;
        set { if (Set(ref _hideProfilePhoto, value)) Raise(nameof(ProfileIcon)); }
    }

    private string? _selfAvatarPath;

    /// <summary>You, for "You" in Send contacts: your picture, WhatsApp name and number.</summary>
    public string? SelfAvatarPath => _selfAvatarPath;
    public string SelfName { get; private set; } = "";
    public string SelfPhone { get; private set; } = "";

    /// <summary>Picture and name for a voice note's sender: you, the contact, or (groups) the member.</summary>
    public (string? Path, string Name) VoicePicture(Message m)
    {
        if (m.IsOutgoing) return (_selfAvatarPath, Helpers.Loc.T("text.you"));
        if (_selectedChat is not { } chat) return (null, m.SenderName);
        return chat.IsGroup ? (m.SenderAvatar, m.SenderName) : (chat.AvatarPath, chat.Name);
    }

    private async void OnAvatar(string chatId, string? path)
    {
        if (chatId == "self")
        {
            _selfAvatarPath = path;
            ProfileIcon = path is null ? new BitmapImage(ProfilePlaceholder)
                                       : await CircleImage.CreateAsync(path) ?? new BitmapImage(ProfilePlaceholder);
            return;
        }
        if (_byId.TryGetValue(chatId, out var chat)) chat.AvatarPath = path;
        else
        {
            // A group member's picture: the bubbles they wrote in the chats on screen, and the one
            // beside a typing bubble they put up before it arrived.
            foreach (var other in _byId.Values)
            {
                if (other.TypingSender == chatId) other.TypingAvatar = path;
                foreach (var m in other.Messages)
                {
                    if (m.Sender == chatId) m.SenderAvatar = path;
                }
            }
        }
    }

    // ───────────── Connection state (live mode) ─────────────

    public bool IsLive => _core is not null;
    public ConnectionState State => _state;
    public string? StatusDetail => _statusDetail;
    public ImageSource? QrImage { get => _qrImage; private set => Set(ref _qrImage, value); }

    /// <summary>This PC was linked when the app last ran (kept in ui.json by the window).</summary>
    public bool Linked { get; set; }
    public event Action? LinkedChanged;

    /// <summary>
    /// Full-window "link your phone" screen. Not while a linked PC is starting up: its chats are
    /// a moment away, and the screen would flash by.
    /// </summary>
    public bool ShowLinkScreen =>
        IsLive && (_state is ConnectionState.Qr or ConnectionState.LoggedOut
                   || FirstSync
                   || (_allChats.Count == 0 && _state != ConnectionState.Connected
                       && !(Linked && _state is ConnectionState.Starting or ConnectionState.Connecting)));

    public bool ShowQr => _state == ConnectionState.Qr && _qrImage is not null;
    public bool ShowLinkProgress => !ShowQr && _state != ConnectionState.Error;

    /// <summary>
    /// Just linked: the recent chats are still arriving from the phone, and the link screen stays up
    /// with a bar until they're in (as WhatsApp's own app does), rather than opening on a few chats
    /// with a message each.
    /// </summary>
    public bool FirstSync => _firstSync && _state is not (ConnectionState.Qr or ConnectionState.LoggedOut or ConnectionState.Error);
    public bool ShowLinkSteps => !FirstSync;
    public string LinkTitle => FirstSync ? Helpers.Loc.T("text.loadingYourChats") : Helpers.Loc.T("text.useWhatsAppOnYourComputer");
    public double SyncBarValue => _syncProgress ?? 0;
    /// <summary>Nothing to measure yet (the phone hasn't said how far it is): the bar just moves.</summary>
    public bool SyncBarIndeterminate => (_syncProgress ?? 0) <= 0;
    private bool _firstSync;
    private int? _syncProgress;

    public string LinkStatusText => _state switch
    {
        _ when FirstSync => (_syncProgress ?? 0) > 0
            ? Helpers.Loc.T("text.loadingYourChatsPercent", _syncProgress)
            : Helpers.Loc.T("text.linkedLoadingYourChatsKeepOpen"),
        ConnectionState.Qr when _qrImage is null => Helpers.Loc.T("text.gettingAQrCode"),
        ConnectionState.Qr => Helpers.Loc.T("text.scanWithWhatsAppOnYourPhone"),
        ConnectionState.Syncing => _statusDetail ?? Helpers.Loc.T("text.linkedLoadingYourChats"),
        ConnectionState.LoggedOut => Helpers.Loc.T("text.youveBeenLoggedOut"),
        ConnectionState.Error => _statusDetail ?? Helpers.Loc.T("text.somethingWentWrong"),
        _ => Helpers.Loc.T("text.connectingToWhatsApp"),
    };

    /// <summary>Thin strip over the chat list while reconnecting/syncing with chats already shown.</summary>
    public bool ShowBanner => IsLive && !ShowLinkScreen && _state != ConnectionState.Connected;

    public string BannerText => _state switch
    {
        ConnectionState.Syncing => _statusDetail ?? Helpers.Loc.T("text.loadingYourChatsEllipsis"),
        ConnectionState.Error => _statusDetail ?? Helpers.Loc.T("text.connectionProblem"),
        _ => Helpers.Loc.T("text.connecting"),
    };

    public bool CanSend => true;
    public string ComposerPlaceholder => Helpers.Loc.T("text.typeAMessage");

    /// <summary>
    /// A state's detail sentence, in the language the app runs in. The core names the sentence
    /// (a key the app's own words are filed under) and what it names — an error's text, a
    /// percentage — because a connection's words are the app's to say, not the connection's. A key
    /// this build has no words for (a core newer than the app) says nothing, and the state's own
    /// sentence stands in.
    /// </summary>
    private static string? StatusSentence(string? key, string? arg) =>
        key is not null && Loc.Try(key) is { } sentence
            ? arg is null ? sentence : string.Format(sentence, arg)
            : null;

    private void OnStatus(string state, string? detail, string? detailArg) =>
        ApplyStatus(state, StatusSentence(detail, detailArg));

    private void ApplyStatus(string state, string? detail)
    {
        if (state is "connecting" or "error" or "loggedOut") RetireHistoryRequests();
        _state = state switch
        {
            "starting" => ConnectionState.Starting,
            "qr" => ConnectionState.Qr,
            "connecting" => ConnectionState.Connecting,
            "syncing" => ConnectionState.Syncing,
            "connected" => ConnectionState.Connected,
            "loggedOut" => ConnectionState.LoggedOut,
            _ => ConnectionState.Error,
        };
        _statusDetail = detail;
        _firstSync = _core?.FirstSync ?? false;
        _syncProgress = _core?.SyncProgress;
        if (_state != ConnectionState.Qr) QrImage = null;
        var linked = _state switch
        {
            ConnectionState.Syncing or ConnectionState.Connected => true,
            ConnectionState.Qr or ConnectionState.LoggedOut => false,
            _ => Linked,
        };
        if (linked != Linked)
        {
            Linked = linked;
            LinkedChanged?.Invoke();
        }
        // (Re)connected: WhatsApp forgot whether you're online; tell it again. Also replace any
        // initial-page request whose local answer was lost during the connection transition.
        if (_state == ConnectionState.Connected)
        {
            _core?.SetPresence(_available);
            if (_selectedChat is { MessagesLoaded: false } chat) Open(chat);
        }
        RaiseConnection();
    }

    private async void OnQr(string code)
    {
        QrImage = await QrRenderer.RenderAsync(code);
        RaiseConnection();
    }

    private void RaiseConnection()
    {
        foreach (var name in new[] { nameof(State), nameof(StatusDetail), nameof(ShowLinkScreen), nameof(ShowQr),
                                     nameof(ShowLinkProgress), nameof(LinkStatusText), nameof(ShowBanner), nameof(BannerText),
                                     nameof(FirstSync), nameof(SyncBarValue), nameof(SyncBarIndeterminate),
                                     nameof(ShowLinkSteps), nameof(LinkTitle) })
            Raise(name);
    }

    public void Logout() => _core?.Logout();

    /// <summary>Problems on the app side (e.g. the core can't start) show like core errors.</summary>
    public void ReportError(string message) => ApplyStatus("error", message);

    // ───────────── Chat list ─────────────

    public Chat? SelectedChat
    {
        get => _selectedChat;
        set
        {
            if (value == _selectedChat) return;
            if (_selectedChat is { } previous) NextHistoryGeneration(previous);
            if (_isSelecting) EndSelect();   // selections belong to the chat they were made in
            StopTyping();   // "typing…" ends in the chat you leave
            Set(ref _selectedChat, value);
            CancelReply();   // a quote belongs to its chat
            if (value is not null) Open(value);
            Raise(nameof(HasSelection));
            Raise(nameof(CanCompose));
        }
    }

    public bool HasSelection => _selectedChat is not null;

    private Chat? _infoPerson;

    /// <summary>
    /// Who Contact info is about: the open chat, or someone picked out of a group's messages.
    /// </summary>
    public Chat? InfoChat => _infoPerson ?? _selectedChat;

    /// <summary>Shows someone from a group in Contact info (null puts the open chat back).</summary>
    public void ShowPerson(Chat? person)
    {
        _infoPerson = person;
        Raise(nameof(InfoChat));
    }

    /// <summary>The message box shows: a chat is open, and it isn't a channel (those are read-only).</summary>
    public bool CanCompose => _selectedChat is { IsChannel: false };

    public int PinnedCount => _allChats.Count(c => c.IsPinned && !c.IsArchived);

    /// <summary>Pins/unpins right away; the core syncs it to the phone and sends back the result.</summary>
    public void SetPinned(Chat chat, bool pinned)
    {
        chat.IsPinned = pinned;
        chat.PinnedAt = pinned ? DateTimeOffset.Now.ToUnixTimeSeconds() : 0;
        Reorder();
        SyncVisible();
        if (chat.Id.Length > 0) _core?.SetPinned(chat.Id, pinned);
    }

    /// <summary>Number of chats with unread messages (the badge on the Chats rail item).</summary>
    public int UnreadChats => _allChats.Count(c => c.HasUnread);

    public string SearchText
    {
        get => _searchText;
        set { if (Set(ref _searchText, value)) SyncVisible(); }
    }

    private void Open(Chat chat)
    {
        NextHistoryGeneration(chat);
        // Only the open chat has an "unread messages" band.
        foreach (var other in _allChats.Where(c => c != chat && c.MessagesLoaded)) RemoveUnreadDivider(other);
        chat.UnreadMark = chat.Unread;
        if (chat.MessagesLoaded || _core is null) PlaceUnreadDivider(chat);
        if (_core is not null && chat.Id.Length > 0)
        {
            chat.OlderRetries = 0;
            // A windowful, and nothing more until you scroll — unless there are unread messages,
            // whose band is placed by counting them back from the end of what is loaded, so that
            // page comes whole.
            if (!chat.MessagesLoaded)
            {
                var limit = chat.UnreadMark > 0 ? Page : FirstPage;
                if (chat.IsChannel)
                {
                    // Channels deliberately keep their existing unowned snapshot/page events.
                    _core.LoadMessages(chat.Id, limit, NewRequestId(), chat.HistoryGeneration);
                }
                else
                {
                    var request = BeginHistoryRequest(chat, "initialPage", "replace", "conversation");
                    _core.LoadMessages(chat.Id, limit, request.Id, request.Generation);
                }
            }
            else if (IsShort(chat)) LoadOlder(chat);   // the phone didn't answer last time: ask again
            if (chat.Unread > 0 || chat.MarkedUnread) _core.MarkRead(chat.Id);
            if (!chat.IsGroup) _core.WatchPresence(chat.Id);   // online / last seen / typing
            else _core.GroupMembers(chat.Id);                  // its members and details (the intro card, Group info)
        }
        chat.Unread = 0;
        chat.MarkedUnread = false;
        if (_core is null)
        {
            chat.HistoryComplete = true;
            if (chat.IsGroup && chat.GroupInfo is null)
                chat.GroupInfo = new GroupInfoDto(chat.Status.Split(',').Length, 2, "Rebecca", DateTimeOffset.Now.AddDays(-40).ToUnixTimeSeconds(), "", true);
        }
    }

    private void Track(Chat chat)
    {
        chat.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(Chat.Unread)) Raise(nameof(UnreadChats)); };
        _allChats.Add(chat);
        if (chat.Id.Length > 0) _byId[chat.Id] = chat;
    }

    private void OnChats(IReadOnlyList<ChatDto> snapshot)
    {
        var seen = new HashSet<string>();
        foreach (var dto in snapshot)
        {
            Upsert(dto);
            seen.Add(dto.Id);
        }
        foreach (var gone in _allChats.Where(c => !seen.Contains(c.Id)).ToList())
        {
            if (gone == _selectedChat) SelectedChat = null;
            else NextHistoryGeneration(gone);
            _allChats.Remove(gone);
            _byId.Remove(gone.Id);
        }
        Reorder();
        SyncVisible();
        RaiseConnection();   // the link screen depends on whether any chats exist
        Raise(nameof(UnreadChats));
    }

    internal Chat Upsert(ChatDto dto)
    {
        if (!_byId.TryGetValue(dto.Id, out var chat))
        {
            chat = new Chat { Id = dto.Id, Name = dto.Name, IsGroup = dto.IsGroup, Status = dto.IsGroup ? Helpers.Loc.T("text.group") : "" };
            Track(chat);
        }

        chat.Name = dto.Name;
        chat.AvatarPath = dto.Avatar;
        chat.IsPinned = dto.Pinned;
        chat.PinnedAt = dto.PinnedAt;
        chat.LastActivity = Format.FromUnix(dto.LastTs);
        chat.Time = Format.ListTime(chat.LastActivity);
        chat.PreviewSender = dto.LastSender is { Length: > 0 } who ? who + ":" : "";
        chat.Preview = Format.PreviewLine(dto.Preview);
        chat.PreviewGlyph = Format.PreviewGlyph(dto.Preview.Kind);
        chat.LastDelivery = dto.LastFromMe && dto.Preview.Kind != "call" ? Format.ToDelivery(dto.LastStatus) : Delivery.None;   // a call has no ticks

        // Messages arriving in the open chat are read as they come in.
        if (chat == _selectedChat && (dto.Unread > 0 || dto.MarkedUnread)) _core?.MarkRead(chat.Id);
        chat.Unread = chat == _selectedChat ? 0 : dto.Unread;
        chat.MarkedUnread = chat != _selectedChat && dto.MarkedUnread;
        chat.Ephemeral = dto.Ephemeral;

        chat.IsArchived = dto.Archived;
        chat.IsMuted = dto.Muted;
        chat.IsBlocked = dto.Blocked;
        chat.IsSaved = dto.Saved || dto.IsGroup;
        chat.IsFavourite = _favourites.Contains(dto.Id);
        chat.PushName = dto.PushName ?? "";
        chat.PhoneRegion = dto.Phone?.Region ?? "";
        chat.PhoneCode = dto.Phone?.Code ?? "";
        chat.PhoneNational = dto.Phone?.National ?? "";
        chat.Pins = dto.PinnedMessages ?? [];
        return chat;
    }

    /// <summary>Pinned first (newest pin on top), then most recent, like WhatsApp.</summary>
    private void Reorder()
    {
        var ordered = _allChats.OrderByDescending(c => c.IsPinned).ThenByDescending(c => c.IsPinned ? c.PinnedAt : 0)
                               .ThenByDescending(c => c.LastActivity).ToList();
        _allChats.Clear();
        _allChats.AddRange(ordered);
    }

    /// <summary>Applies search/archive filtering with minimal collection changes (keeps scroll and selection).</summary>
    private void SyncVisible()
    {
        var target = _allChats
            .Where(Visible)
            .Where(c => c.Name.Contains(_searchText, StringComparison.CurrentCultureIgnoreCase))
            .ToList();

        var keep = target.ToHashSet();
        for (var i = Chats.Count - 1; i >= 0; i--)
            if (!keep.Contains(Chats[i])) Chats.RemoveAt(i);

        for (var i = 0; i < target.Count; i++)
        {
            if (i < Chats.Count && Chats[i] == target[i]) continue;
            var existing = Chats.IndexOf(target[i]);
            if (existing >= 0) Chats.Move(existing, i);
            else Chats.Insert(i, target[i]);
        }
    }

    // ───────────── Messages ─────────────

    /// <summary>What a chat opens with: a windowful, with room to spare.</summary>
    private const int FirstPage = 40;

    /// <summary>
    /// What a chat with unread messages opens with: enough of them to place the band, which is
    /// counted back from the end of what is loaded. (One you're caught up on opens on
    /// <see cref="FirstPage"/> and stays there until you scroll: nothing is loaded behind your back.)
    /// </summary>
    private const int Page = 300;

    /// Two phone attempts (the first address and its alias) plus margin, never shorter than the
    /// old 30-second fallback and bounded so a bad AB value cannot leave a timer for hours.
    private TimeSpan HistoryFallbackDelay => TimeSpan.FromMilliseconds(
        Math.Clamp(2 * _historyTimeout.TotalMilliseconds + 5000, 30000, 300000));

    private void OnMessages(string chatId, IReadOnlyList<MessageDto> messages)
    {
        if (!_byId.TryGetValue(chatId, out var chat)) return;
        if (!chat.IsChannel)
        {
            // Normal initial pages arrive as owned historyPage events. The unowned empty event is
            // an explicit clear; a nonempty normal-chat snapshot must never replace this view.
            if (messages.Count != 0) return;
            NextHistoryGeneration(chat);
        }
        ApplyInitialPage(chat, messages);
    }

    private void ApplyInitialPage(Chat chat, IReadOnlyList<MessageDto> messages)
    {
        chat.Messages.ReplaceAll(WithDays(messages.Select(dto => Format.ToMessage(dto, chat.IsGroup))));
        chat.MessagesLoaded = true;
        chat.LoadingOlder = false;
        if (chat == _selectedChat) PlaceUnreadDivider(chat);
        UpdateRuns(chat);   // once for the page, not once per message, and once the band is in place
        if (chat == _selectedChat) ConversationChanged?.Invoke();
        // What the first frame doesn't need waits for it: the pictures to fetch and the details to
        // backfill, on the next turn of the message loop, once that frame has been drawn. Nothing
        // else follows by itself: a page past the first is asked for when you scroll up to it
        // (MainWindow's view-changed threshold), so the list — and the scrollbar's thumb with it —
        // stays the size it opened at until you go looking for more.
        var generation = chat.HistoryGeneration;
        void AfterFirstFrame()
        {
            if (generation != chat.HistoryGeneration
                || !_byId.TryGetValue(chat.Id, out var tracked)
                || !ReferenceEquals(tracked, chat)) return;
            RequestMedia(chat, chat.Messages);
            BackfillIfNeeded(chat, messages);
            // A newly linked device only gets a message or two for most chats: nothing to read, so
            // there is no scrolling to ask for the rest with.
            if (chat == _selectedChat && messages.Count < 25) LoadOlder(chat);
        }
        if (Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread() is { } ui)
            ui.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, AfterFirstFrame);
        else AfterFirstFrame();
    }

    /// <summary>A page's bubbles with a day divider at each new day, in the order they go in.</summary>
    private static List<Message> WithDays(IEnumerable<Message> messages)
    {
        var rows = new List<Message>();
        Message? previous = null;
        foreach (var message in messages)
        {
            if (previous is null || previous.Timestamp.Date != message.Timestamp.Date)
                rows.Add(new Message { Kind = MessageKind.DateDivider, Text = Format.DayLabel(message.Timestamp), Timestamp = message.Timestamp });
            rows.Add(message);
            previous = message;
        }
        return rows;
    }

    /// <summary>
    /// Asks the core for messages older than the oldest one shown. The core answers from its
    /// store, or asks the phone (which can take a few seconds, or never come if it's offline).
    /// </summary>
    public async void LoadOlder(Chat? chat, int limit = 100)
    {
        if (_core is null || chat is null || !chat.MessagesLoaded || chat.LoadingOlder || chat.HistoryComplete
            || HasPendingConversationHistory(chat)) return;
        var oldest = OldestMessage(chat);
        if (oldest is null) return;
        if (DateTime.Now < chat.RetryOlderAfter) return;   // the phone didn't answer a moment ago

        HistoryRequest? request = null;
        chat.LoadingOlder = true;
        if (chat.IsChannel)
        {
            // Channel pages intentionally retain their existing event path.
            _core.LoadOlder(chat.Id, oldest.UnixTs, oldest.Id, oldest.IsOutgoing, oldest.Sender,
                            limit, NewRequestId(), chat.HistoryGeneration);
        }
        else
        {
            request = BeginHistoryRequest(chat, "scrollBack", "prepend", "conversation", oldest.Id, oldest.UnixTs);
            _core.LoadOlder(chat.Id, oldest.UnixTs, oldest.Id, oldest.IsOutgoing, oldest.Sender,
                            limit, request.Id, request.Generation);
        }

        await Task.Delay(HistoryFallbackDelay);   // fallback only; the core uses its AB timeout per attempt
        if (request is not null)
        {
            if (!IsCurrent(request, chat)) return;
            _core.CancelHistory(request.Id);
            if (!CompleteHistoryRequest(request)) return;
        }
        else if (!chat.LoadingOlder || OldestMessage(chat) != oldest)
        {
            return;
        }
        // No answer (phone offline?): stop the spinner, and don't ask again on every scroll.
        chat.LoadingOlder = false;
        RetryOlderLater(chat, request?.Id ?? "");
    }

    /// <summary>Too few messages to scroll: scrolling up can't ask for more, so the app has to.</summary>
    private static bool IsShort(Chat chat) => chat.Messages.Count(m => m.Kind != MessageKind.DateDivider) < 25;

    /// <summary>
    /// The phone didn't answer (asleep, offline): not again for a minute, and for a short chat
    /// that's still open, once more by itself then (three times at most per opening).
    /// </summary>
    private async void RetryOlderLater(Chat chat, string failedRequestId)
    {
        chat.RetryOlderAfter = DateTime.Now.AddMinutes(1);
        if (chat.OlderRetryQueued || chat.OlderRetries >= 3 || !IsShort(chat)) return;
        var generation = chat.HistoryGeneration;
        chat.OlderRetryQueued = true;
        chat.OlderRetries++;
        await Task.Delay(TimeSpan.FromSeconds(62));
        chat.OlderRetryQueued = false;
        if (chat.HistoryGeneration != generation || _historyRequests.ContainsKey(failedRequestId)) return;
        if (chat == _selectedChat && IsShort(chat)) LoadOlder(chat);
    }

    /// <summary>Retries a failed initial page only in the same chat generation and connection.</summary>
    private async void RetryInitialPage(Chat chat, string failedRequestId, ulong generation)
    {
        await Task.Delay(TimeSpan.FromSeconds(1));
        if (chat.HistoryGeneration != generation
            || _historyRequests.ContainsKey(failedRequestId)
            || chat.MessagesLoaded
            || chat != _selectedChat
            || _state != ConnectionState.Connected
            || HasPendingConversationHistory(chat)) return;
        Open(chat);
    }

    /// <summary>The window scrolls to and flashes this message (it's in the loaded list now).</summary>
    public event Action<string>? RevealMessage;

    /// <summary>
    /// Shows a message of the open chat: at once when it's loaded, else through one owned local
    /// around-window. An empty reveal never turns into an automatic scroll-back request.
    /// </summary>
    public async void Reveal(string messageId, long ts)
    {
        if (_selectedChat is not { } chat) return;
        if (Everything(chat).Any(m => m.Id == messageId))
        {
            RevealMessage?.Invoke(messageId);
            return;
        }
        var oldest = OldestMessage(chat);
        if (_core is null || oldest is null) return;
        NextHistoryGeneration(chat);
        var request = BeginHistoryRequest(chat, "around", "reveal", "conversation", oldest.Id, oldest.UnixTs, messageId);
        chat.LoadingOlder = true;
        _core.LoadOlderUntil(chat.Id, oldest.UnixTs, oldest.Id, oldest.IsOutgoing, oldest.Sender,
                             ts, messageId, request.Id, request.Generation);

        await Task.Delay(TimeSpan.FromSeconds(30));
        if (!IsCurrent(request, chat)) return;
        _core.CancelHistory(request.Id);
        if (CompleteHistoryRequest(request)) chat.LoadingOlder = false;
    }

    /// <summary>Applies a page only while its requesting chat object and generation still own it.</summary>
    private void OnHistoryPage(HistoryPageEvent page)
    {
        if (!TryOwnPage(page, out var request, out var chat))
        {
            // An unknown/late id is simply ignored. A known id with mismatched ownership is a
            // failed request, not a reason to leave its spinner and registry entry up forever.
            if (_historyRequests.TryGetValue(page.RequestId, out var mismatched)
                && CompleteHistoryRequest(mismatched))
            {
                _core?.CancelHistory(mismatched.Id);
                if (mismatched.View == "conversation") mismatched.Chat.LoadingOlder = false;
                if (mismatched.Insertion == "prepend") RetryOlderLater(mismatched.Chat, mismatched.Id);
                else if (mismatched.Insertion == "replace")
                    RetryInitialPage(mismatched.Chat, mismatched.Id, mismatched.Generation);
            }
            return;
        }
        if (page.State is "retrying" or "pending") return;   // same owner; keep waiting
        if (!CompleteHistoryRequest(request)) return;
        if (request.View == "conversation") chat.LoadingOlder = false;

        if (page.Insertion == "storeOnly") return;   // media details arrive as in-place updates
        var messages = page.Messages ?? [];
        if (page.Insertion == "replace")
        {
            if (page.State is "succeeded" or "empty") ApplyInitialPage(chat, messages);
            else if (page.State is "failed" or "timedOut") RetryInitialPage(chat, request.Id, request.Generation);
            return;
        }
        // A page for an anchor that is no longer the visible oldest row is stale even if its
        // request id matches. Reject it before Prepend or RevealMessage, not inside ChatLayout.
        if (!AnchorStillCurrent(request, chat)) return;

        if (page.Insertion == "prepend")
        {
            if (page.State == "succeeded" && messages.Count > 0)
            {
                ApplyOlderPage(chat, messages, page.Complete, request.Id);
            }
            else if (page.State == "empty" && page.Complete)
            {
                chat.HistoryComplete = true;
            }
            else if (page.State is "empty" or "failed" or "timedOut")
            {
                RetryOlderLater(chat, request.Id);
            }
            return;
        }
        if (page.Insertion == "reveal" && page.State == "succeeded" && page.TargetFound)
            ApplyRevealPage(chat, messages, request.TargetId);
    }

    /// <summary>Channels keep their existing page event; normal-chat older pages never use it.</summary>
    private void OnOlderMessages(string chatId, IReadOnlyList<MessageDto> messages, bool complete)
    {
        if (!_byId.TryGetValue(chatId, out var chat) || !chat.IsChannel) return;
        ApplyOlderPage(chat, messages, complete, retryRequestId: "");
    }

    /// <summary>Merges an owned around-window without discarding the rows already on screen.</summary>
    private void ApplyRevealPage(Chat chat, IReadOnlyList<MessageDto> messages, string? targetId)
    {
        // PlaceUnreadDivider consumed UnreadMark when the page opened. Preserve the band itself,
        // and the real message below it, rather than trying to create it a second time.
        var unreadBand = chat.Messages.FirstOrDefault(message => message.IsUnreadDivider);
        var unreadBandIndex = unreadBand is null ? -1 : chat.Messages.IndexOf(unreadBand);
        string? unreadAnchorId = null;
        var bandBeforeDayDivider = false;
        if (unreadBandIndex >= 0)
        {
            var anchorIndex = unreadBandIndex + 1;
            bandBeforeDayDivider = anchorIndex < chat.Messages.Count && chat.Messages[anchorIndex].Kind == MessageKind.DateDivider;
            if (bandBeforeDayDivider) anchorIndex++;
            if (anchorIndex < chat.Messages.Count) unreadAnchorId = chat.Messages[anchorIndex].Id;
        }

        var known = MessageIds(chat);
        var fresh = messages.Where(dto => !known.Contains(dto.Id)).ToList();
        var converted = fresh.Select(dto => Format.ToMessage(dto, chat.IsGroup)).ToList();
        // OrderBy is stable: existing rows keep their relative order at equal timestamps, and the
        // core's before/target/after order is retained among the fresh rows.
        var combined = chat.Messages.Where(message => message.Kind != MessageKind.DateDivider)
            .Concat(converted)
            .OrderBy(message => message.Timestamp)
            .ToList();
        chat.Messages.ReplaceAll(WithDays(combined));
        chat.MessagesLoaded = true;
        chat.LoadingOlder = false;
        RequestMedia(chat, converted);
        BackfillIfNeeded(chat, fresh);

        if (unreadBand is not null)
        {
            var index = -1;
            for (var i = 0; i < chat.Messages.Count && unreadAnchorId is not null; i++)
            {
                var row = chat.Messages[i];
                if (row.Id == unreadAnchorId || row.AlbumItems?.Any(item => item.Id == unreadAnchorId) == true)
                {
                    index = i;
                    break;
                }
            }
            if (index < 0) index = Math.Min(unreadBandIndex, chat.Messages.Count);
            if (index > 0 && bandBeforeDayDivider && chat.Messages[index - 1].Kind == MessageKind.DateDivider) index--;
            chat.Messages.Insert(index, unreadBand);
        }
        UpdateRuns(chat);
        if (chat == _selectedChat) ConversationChanged?.Invoke();
        if (targetId is not null && Everything(chat).Any(message => message.Id == targetId))
            RevealMessage?.Invoke(targetId);
    }

    /// <summary>
    /// Set by the self-test: what each older page cost to take in, section by section — making
    /// messages out of the page, putting them in front of the rest, and re-reading the runs over
    /// the whole conversation. Rows is the page's size, Fresh how much of it the chat didn't have.
    /// </summary>
    internal static List<(int Rows, int Fresh, double ConvertMs, double PrependMs, double RunsMs, double TotalMs)>? PageLog;

    private void ApplyOlderPage(Chat chat, IReadOnlyList<MessageDto> messages, bool complete, string? retryRequestId)
    {
        var timed = PageLog is not null;   // the self-test's stopwatches
        var began = timed ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        static double Since(long from, long to) => System.Diagnostics.Stopwatch.GetElapsedTime(from, to).TotalMilliseconds;

        chat.LoadingOlder = false;
        if (complete) chat.HistoryComplete = true;

        var known = MessageIds(chat);
        var fresh = messages.Where(d => !known.Contains(d.Id)).ToList();
        if (fresh.Count == 0)
        {
            if (!complete && retryRequestId is not null) RetryOlderLater(chat, retryRequestId);
            return;
        }
        var after = OldestMessage(chat)?.Id;
        var older = fresh.Select(d => Format.ToMessage(d, chat.IsGroup)).ToList();
        var converted = timed ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        Prepend(chat, older);
        var prepended = timed ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        UpdateRuns(chat);
        var ran = timed ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        RequestMedia(chat, older);
        BackfillIfNeeded(chat, fresh, after);

        // Keep filling a scroll-back until there's enough to scroll through. A null retry id
        // suppresses automatic continuation for callers that only wanted one owned page.
        if (!complete && retryRequestId is not null && chat.Messages.Count(m => m.Kind != MessageKind.DateDivider) < 25)
            LoadOlder(chat);
        if (timed)
            PageLog!.Add((messages.Count, fresh.Count, Since(began, converted), Since(converted, prepended),
                          Since(prepended, ran), Since(began, System.Diagnostics.Stopwatch.GetTimestamp())));
    }

    /// <summary>Inserts older messages (oldest first) above the current ones, fixing up day dividers.</summary>
    private static void Prepend(Chat chat, List<Message> older)
    {
        var block = new List<Message>();
        foreach (var m in older)
        {
            var last = block.LastOrDefault(x => x.Kind != MessageKind.DateDivider);
            if (last is null || last.Timestamp.Date != m.Timestamp.Date)
                block.Add(new Message { Kind = MessageKind.DateDivider, Text = Format.DayLabel(m.Timestamp), Timestamp = m.Timestamp });
            block.Add(m);
        }

        // The existing first divider is redundant if the older block ends on the same day.
        if (chat.Messages.FirstOrDefault() is { Kind: MessageKind.DateDivider } first
            && first.Timestamp.Date == older[^1].Timestamp.Date)
            chat.Messages.RemoveAt(0);

        // One notification for the whole block: each row on its own was another height for the
        // layout to make room for, another pass of its measure asked for, and nothing to show for it.
        chat.Messages.InsertRange(0, block);
    }

    private void OnMessage(string chatId, MessageDto dto)
    {
        // Their message is in: they've stopped typing (don't wait for WhatsApp's "paused").
        if (!dto.FromMe && _byId.TryGetValue(chatId, out var sender) && sender.IsTyping)
        {
            _typingVersion[sender] = _typingVersion.GetValueOrDefault(sender) + 1;
            sender.TypingText = "";
        }
        // Notify even for chats that aren't loaded (the core already stored the message).
        if (!dto.FromMe && _byId.TryGetValue(chatId, out var incoming) && !Everything(incoming).Any(m => m.Id == dto.Id)
            && DateTimeOffset.Now.ToUnixTimeSeconds() - dto.Ts < 300)   // not old ones arriving late
            IncomingMessage?.Invoke(incoming, Format.ToMessage(dto, incoming.IsGroup));
        if (!_byId.TryGetValue(chatId, out var chat) || !chat.MessagesLoaded) return;
        if (Everything(chat).Any(m => m.Id == dto.Id)) return;
        var message = Format.ToMessage(dto, chat.IsGroup);
        message.AnimateIn = true;
        Append(chat, message);
        UpdateRuns(chat);
        RequestMedia(chat, (Message[])[message]);
        if (chat == _selectedChat) MessageArrived?.Invoke(message);
    }

    /// <summary>
    /// Adds a message, inserting a "Today"/"Yesterday"/date divider when the day changes.
    /// The runs are left to the caller: grouping the conversation walks all of it, and a page of
    /// a hundred messages would have done that a hundred times over before painting one bubble.
    /// </summary>
    private static void Append(Chat chat, Message message)
    {
        // Against the conversation's last word, not a list of one: WithDays alone always sees a
        // new day (its previous starts empty), which put a "Today" divider over every message.
        var last = chat.Messages.LastOrDefault(m => m.Kind != MessageKind.DateDivider);
        if (last is null || last.Timestamp.Date != message.Timestamp.Date)
            chat.Messages.Add(new Message { Kind = MessageKind.DateDivider, Text = Format.DayLabel(message.Timestamp), Timestamp = message.Timestamp });
        chat.Messages.Add(message);
    }

    /// <summary>
    /// Photos and videos sent together (same person, each within 90 seconds of the one before,
    /// no captions or replies) become one album bubble, like WhatsApp. Runs that grow (a new
    /// photo arriving) join their album; an album down to one item goes back to a single bubble.
    /// </summary>
    private static void Albumize(Chat chat)
    {
        var list = chat.Messages;
        static bool Candidate(Message m) =>
            m.Kind is MessageKind.Image or MessageKind.Video && !m.IsGif && !m.IsVideoNote && !m.IsDeleted
            && m.Text.Length == 0 && !m.HasReply && !m.Id.StartsWith("pending-");
        static IEnumerable<Message> Items(Message m) => m.AlbumItems ?? (Message[])[m];

        for (var i = 0; i < list.Count; i++)
        {
            var first = list[i];
            if (first.IsStickerPair) continue;   // rows of stickers are PairStickers' business
            if (first.Kind != MessageKind.Album && !Candidate(first)) continue;
            var end = i;
            while (end + 1 < list.Count)
            {
                var next = list[end + 1];
                if (next.IsStickerPair) break;
                if (next.Kind != MessageKind.Album && !Candidate(next)) break;
                var last = Items(list[end]).Last();
                var head = Items(next).First();
                if (!SamePerson(last, head) || Math.Abs(head.UnixTs - last.UnixTs) > 90) break;
                end++;
            }
            // The grouping's items, by index: `Skip(i)` walked the chat from its first message for
            // every album in it, so a scan of a long conversation was quadratic in its length and
            // allocated an enumerator per album — and this scan runs on every page that scrolls in.
            var items = new List<Message>(end - i + 2);
            for (var k = i; k <= end; k++) items.AddRange(Items(list[k]));
            if (items.Count < 2)
            {
                if (first.Kind == MessageKind.Album) list[i] = items[0];   // down to one: a normal bubble
                continue;
            }
            if (end == i && first.Kind == MessageKind.Album && first.AlbumItems!.SequenceEqual(items)) continue;

            // A fresh album each time it changes, so its bubble is drawn again with the new items and time.
            for (var k = end; k > i; k--) list.RemoveAt(k);
            list[i] = AlbumOf(items);
        }
    }

    /// <summary>One message standing for several: its bubble (or row) takes the last item's time.</summary>
    private static Message AlbumOf(List<Message> items)
    {
        var lastItem = items[^1];
        return new Message
        {
            Id = "album-" + items[0].Id,
            Kind = MessageKind.Album,
            IsOutgoing = lastItem.IsOutgoing,
            SenderName = items[0].SenderName,
            Sender = items[0].Sender,
            SenderAvatar = items[0].SenderAvatar,
            Forwarded = items[0].Forwarded,
            Time = lastItem.Time,
            Timestamp = lastItem.Timestamp,
            UnixTs = lastItem.UnixTs,
            Delivery = lastItem.Delivery,
            AlbumItems = items,
        };
    }

    /// <summary>
    /// Stickers sent one after another from the same person become rows of two, like WhatsApp: a
    /// run of them reads as a grid instead of a column of single stickers. Their send times don't
    /// matter — only that nobody else spoke in between — and the row carries the last one's time.
    /// A row that loses a partner goes back to a plain sticker.
    /// </summary>
    private static void PairStickers(Chat chat)
    {
        var list = chat.Messages;
        static bool Sticker(Message m) => m.Kind == MessageKind.Sticker || m.IsStickerPair;
        static IEnumerable<Message> Items(Message m) => m.AlbumItems ?? (Message[])[m];

        for (var i = 0; i < list.Count; i++)
        {
            if (!Sticker(list[i])) continue;
            var end = i;
            while (end + 1 < list.Count && Sticker(list[end + 1]))
            {
                var last = Items(list[end]).Last();
                var head = Items(list[end + 1]).First();
                if (!SamePerson(last, head)) break;
                end++;
            }
            // The grouping's items, by index: `Skip(i)` walked the chat from its first message for
            // every album in it, so a scan of a long conversation was quadratic in its length and
            // allocated an enumerator per album — and this scan runs on every page that scrolls in.
            var items = new List<Message>(end - i + 2);
            for (var k = i; k <= end; k++) items.AddRange(Items(list[k]));
            if (items.Count < 2)
            {
                if (list[i].IsStickerPair) list[i] = items[0];   // down to one: a normal sticker
                continue;
            }
            if (end == i && list[i].IsStickerPair && list[i].AlbumItems!.SequenceEqual(items)) continue;

            for (var k = end; k > i; k--) list.RemoveAt(k);
            list[i] = AlbumOf(items);
        }
    }

    /// <summary>
    /// Two messages are one person's when they came from the same address — not when they carry the
    /// same name: a label changes under a chain (an unsaved contact shown by their number until the
    /// name they set arrives, an address before it maps to a phone), and the run would break in the
    /// middle, giving two of their own messages the room of two different people and the name and
    /// face beside both. A message with no address of its own — every message in a chat with one
    /// other person, where the chat is them — is its sender's name.
    /// </summary>
    private static bool SamePerson(Message a, Message b) =>
        a.IsOutgoing == b.IsOutgoing
        && (a.Sender.Length > 0 || b.Sender.Length > 0 ? a.Sender == b.Sender : a.SenderName == b.SenderName);

    /// <summary>
    /// Runs of messages from the same person (broken by someone else, a notice or a new day).
    /// The first of a run says who wrote it, and its bubble draws the tail: the point off its top
    /// corner. So does a bubble that follows one drawn without a bubble of its own (a sticker, an
    /// emoji-only message): nothing sits above it to continue from, so it opens a run of its own.
    /// A channel's post has none, whatever its place: WhatsApp draws each post as a card of its
    /// own, rounded on all four corners.
    /// </summary>
    public static void UpdateRuns(Chat chat)
    {
        Albumize(chat);
        PairStickers(chat);
        var list = chat.Messages;
        static bool SameRun(Message a, Message b) =>
            a.Kind is not (MessageKind.DateDivider or MessageKind.System) && b.Kind is not (MessageKind.DateDivider or MessageKind.System)
            && SamePerson(a, b);
        for (var i = 0; i < list.Count; i++)
        {
            var m = list[i];
            if (m.Kind == MessageKind.DateDivider) continue;
            var first = i == 0 || !SameRun(list[i - 1], m);
            m.StartsRun = first;
            m.HasTail = !m.IsPost && (first || (!m.Floats && list[i - 1].Floats));
            m.RoomAbove = m.Floats && i > 0 && !list[i - 1].Floats;
        }
    }

    // ───────────── Sending and replying ─────────────

    private Message? _replyingTo;

    /// <summary>The message the composer is replying to (swipe right or "Reply" on it).</summary>
    public Message? ReplyingTo
    {
        get => _replyingTo;
        private set
        {
            if (!Set(ref _replyingTo, value)) return;
            Raise(nameof(IsReplying));
            Raise(nameof(ReplyingToName));
            Raise(nameof(ReplyingToPreview));
            Raise(nameof(ReplyingToGlyph));
            Raise(nameof(ReplyingToThumb));
            Raise(nameof(ReplyingToFromMe));
        }
    }

    public bool IsReplying => _replyingTo is not null;
    public string ReplyingToName => _replyingTo is null ? "" : AuthorName(_replyingTo);
    public string ReplyingToPreview => _replyingTo is null ? "" : Format.QuotePreview(_replyingTo);
    public string ReplyingToGlyph => _replyingTo is null ? "" : Format.QuoteGlyph(_replyingTo);

    /// <summary>The picture of what you're replying to (its file when downloaded, else its preview).</summary>
    public string? ReplyingToThumb => _replyingTo switch
    {
        { Kind: MessageKind.Image or MessageKind.Sticker, MediaPath: { } p } when File.Exists(p) => p,
        { Kind: MessageKind.Image or MessageKind.Video or MessageKind.Sticker or MessageKind.Location or MessageKind.File, Thumb: { Length: > 0 } t } => t,
        _ => null,
    };
    public bool ReplyingToFromMe => _replyingTo?.IsOutgoing ?? false;

    public void BeginReply(Message message)
    {
        if (message.AlbumItems is { Count: > 0 } album) message = album[^1];   // an album: its last item
        if (message.Kind == MessageKind.DateDivider || message.Delivery is Delivery.Pending or Delivery.Failed) return;
        ReplyingTo = message;
    }

    public void CancelReply() => ReplyingTo = null;

    /// <summary>"You", the group member, or the person you're chatting with.</summary>
    private string AuthorName(Message m) =>
        m.IsOutgoing ? Helpers.Loc.T("text.you") : m.SenderName.Length > 0 ? m.SenderName : _selectedChat?.Name ?? "";

    /// <summary>
    /// Adds the message to the open chat right away (clock icon) and hands it to the core;
    /// <see cref="OnSent"/> swaps in the real id and a tick. Sample mode just shows it as sent.
    /// </summary>
    public bool Send(string text, IReadOnlyList<Mention>? mentions = null, LinkPreviews.Card? link = null, IReadOnlyList<string>? everyone = null)
    {
        text = text.Trim();
        if (_selectedChat is not { } chat || text.Length == 0) return false;
        // @mentions: the bubble shows "@Name" (marked for colour), WhatsApp gets "@<number>".
        var wire = text;
        var mentioned = new List<string>();
        var all = false;
        foreach (var (name, jid, mentionChat, phone) in mentions ?? [])
        {
            var token = "@" + name;
            if (jid == "all")
            {
                // "@all" stays as it is; everyone is mentioned.
                if (text.Contains(token, StringComparison.Ordinal) && everyone is { Count: > 0 })
                {
                    all = true;
                    text = text.Replace(token, "@\u2068all\u2069");
                    mentioned.AddRange(everyone.Where(j => !mentioned.Contains(j)));
                }
                continue;
            }
            var at = wire.IndexOf(token, StringComparison.Ordinal);
            if (at < 0) continue;
            wire = wire[..at] + "@" + jid.Split('@')[0] + wire[(at + token.Length)..];
            var shown = text.IndexOf(token, StringComparison.Ordinal);
            if (shown >= 0) text = text[..shown] + "@\u2068" + name + "\u2063" + mentionChat + "\u2063" + phone + "\u2069" + text[(shown + token.Length)..];
            if (!mentioned.Contains(jid)) mentioned.Add(jid);
        }

        var now = DateTime.Now;
        var quote = _replyingTo;
        var message = new Message
        {
            Id = "pending-" + Guid.NewGuid().ToString("N"),
            Text = text,
            Time = Format.Clock(now),
            Timestamp = now,
            UnixTs = DateTimeOffset.Now.ToUnixTimeSeconds(),
            IsOutgoing = true,
            Delivery = _core is null ? Delivery.Sent : Delivery.Pending,
            ReplyId = quote?.Id ?? "",
            ReplyName = quote is null ? "" : AuthorName(quote),
            ReplyPreview = quote is null ? "" : Format.QuotePreview(quote),
            ReplyGlyph = quote is null ? "" : Format.QuoteGlyph(quote),
            ReplyFromMe = quote?.IsOutgoing ?? false,
        };
        message.AnimateIn = true;
        RemoveUnreadDivider(chat);   // you've read up to here
        Append(chat, message);
        UpdateRuns(chat);
        CancelReply();
        if (link is not null)
        {
            // The card shows on your bubble right away.
            message.LinkUrl = link.Url;
            message.LinkTitle = link.Title;
            message.LinkDescription = link.Description;
            if (link.Thumb is { } t && File.Exists(t)) message.Thumb = Convert.ToBase64String(File.ReadAllBytes(t));
        }
        _core?.SendText(chat.Id, wire, message.HasReply ? message.ReplyId : null, message.Id, mentioned, link, all);

        chat.Preview = Format.PlainMentions(text);
        chat.PreviewSender = "";
        chat.PreviewGlyph = "";
        chat.Time = message.Time;
        chat.LastActivity = now;
        chat.LastDelivery = message.Delivery;
        Reorder();
        SyncVisible();
        return true;
    }

    /// <summary>A reply typed in a notification: sent to that chat (without opening it), which is then read.</summary>
    public void QuickReply(string chatId, string text)
    {
        if (!_byId.TryGetValue(chatId, out var chat) || text.Trim().Length == 0) return;
        var now = DateTime.Now;
        var message = new Message
        {
            Id = "pending-" + Guid.NewGuid().ToString("N"),
            Text = text.Trim(),
            Time = Format.Clock(now),
            Timestamp = now,
            UnixTs = DateTimeOffset.Now.ToUnixTimeSeconds(),
            IsOutgoing = true,
            Delivery = _core is null ? Delivery.Sent : Delivery.Pending,
        };
        if (chat.MessagesLoaded) Append(chat, message);
        UpdateRuns(chat);
        _core?.SendText(chat.Id, message.Text, null, message.Id);
        if (chat.Unread > 0) _core?.MarkRead(chat.Id);
        chat.Unread = 0;
        chat.Preview = message.Text;
        chat.PreviewSender = "";
        chat.PreviewGlyph = "";
        chat.Time = message.Time;
        chat.LastActivity = now;
        chat.LastDelivery = message.Delivery;
        Reorder();
        SyncVisible();
    }

    /// <summary>Settings › Use 24-hour time changed: every time shown is written again.</summary>
    public void RefreshTimes()
    {
        foreach (var chat in _allChats)
        {
            if (chat.LastActivity != default) chat.Time = Format.ListTime(chat.LastActivity);
            foreach (var m in Everything(chat).Concat(chat.Messages.Where(m => m.AlbumItems is not null)))
                if (m.Timestamp != default && m.Kind != MessageKind.DateDivider) m.Time = Format.Clock(m.Timestamp);
        }
    }

    /// <summary>"Message yourself": the chat with your own number.</summary>
    public bool IsSelf(Chat chat)
    {
        var mine = new string(SelfPhone.Where(char.IsAsciiDigit).ToArray());
        if (mine.Length == 0 || chat.IsGroup) return false;
        var theirs = new string((chat.PhoneCode + chat.PhoneNational).Where(char.IsAsciiDigit).ToArray());
        return theirs == mine || chat.Id.StartsWith(mine + "@");
    }

    /// <summary>Still in the list (not deleted since): back/forward skip ones that are gone.</summary>
    public bool Exists(Chat chat) => _allChats.Contains(chat);

    /// <summary>The chat a message is in (the voice note still playing after you've left it).</summary>
    public Chat? ChatOf(Message message) => _allChats.FirstOrDefault(c => c.Messages.Contains(message));

    /// <summary>Opens a chat by id (a notification was clicked).</summary>
    public void OpenChat(string chatId)
    {
        if (!_byId.TryGetValue(chatId, out var chat)) return;
        SelectedChat = chat;
        ChatOpened?.Invoke(chat);
    }

    /// <summary>A recorded voice note (OGG Opus): its bubble shows at once, then the core uploads it.</summary>
    public void SendVoice(string path, int seconds, byte[] waveform)
    {
        if (_selectedChat is not { } chat) return;
        const string mime = "audio/ogg; codecs=opus";
        var dto = new MessageDto(
            "pending-" + Guid.NewGuid().ToString("N"), true, "", "", DateTimeOffset.Now.ToUnixTimeSeconds(), "voice",
            "", null, 0, new MediaDto(mime, 0, 0, seconds, waveform.Select(b => (int)b).ToArray(), path),
            null, null, null, false, false);
        var message = Format.ToMessage(dto, chat.IsGroup);
        message.Delivery = _core is null ? Delivery.Sent : Delivery.Pending;
        message.AnimateIn = true;
        RemoveUnreadDivider(chat);
        Append(chat, message);
        UpdateRuns(chat);
        _core?.SendMedia(chat.Id, path, "voice", "", mime, 0, 0, seconds, null, message.Id, waveform);

        chat.Preview = Format.QuotePreview(message);
        chat.PreviewSender = "";
        chat.PreviewGlyph = Format.QuoteGlyph(message);
        chat.Time = message.Time;
        chat.LastActivity = DateTime.Now;
        chat.LastDelivery = message.Delivery;
        Reorder();
        SyncVisible();
    }

    private readonly Dictionary<string, CancellationTokenSource> _preparationCancellations = [];

    /// <summary>
    /// A file from the send preview: its bubble shows at once, uploading (ring and ✕), while
    /// photos and videos are made smaller (standard, or HD when asked and bigger than
    /// standard); then the core uploads it. <see cref="OnSent"/> makes it a normal sent message.
    /// </summary>
    public async Task SendFileAsync(OutgoingFile file, bool hd)
    {
        if (_selectedChat is not { } chat) return;
        var thumb = file.Thumb is { } t && File.Exists(t) ? Convert.ToBase64String(File.ReadAllBytes(t)) : null;
        var dto = new MessageDto(
            "pending-" + Guid.NewGuid().ToString("N"), true, "", "", DateTimeOffset.Now.ToUnixTimeSeconds(), file.Kind,
            file.Caption.Trim(), file.Kind == "document" ? file.FileName : null, 0,
            new MediaDto(file.Mime, file.Width, file.Height, file.Seconds, null, file.Path),
            null, null, null, false, false, thumb);
        var message = Format.ToMessage(dto, chat.IsGroup);
        message.Delivery = _core is null ? Delivery.Sent : Delivery.Pending;
        message.IsUploading = _core is not null;
        message.AnimateIn = true;
        Append(chat, message);
        UpdateRuns(chat);
        var (path, width, height, mime, seconds) = (file.Path, file.Width, file.Height, file.Mime, file.Seconds);
        var kind = file.Kind;
        var tempId = message.Id;
        var preparation = new CancellationTokenSource();
        _preparationCancellations[tempId] = preparation;
        var finished = false;
        var keepGenerated = false;
        string? generatedPath = null;

        void FinishPreparation()
        {
            if (finished) return;
            finished = true;
            _preparationCancellations.Remove(tempId);
            preparation.Dispose();
        }

        void DiscardGenerated()
        {
            if (generatedPath is not { } output) return;
            MediaCompression.DeletePreparedOutput(output, file.Path);
            generatedPath = null;
        }

        void FailPreparation(string reason, Exception? error = null)
        {
            if (error is null) AppLog.Write($"preparing {file.Path} ({file.Kind}) failed: {reason}");
            else AppLog.Write($"preparing {file.Path} ({file.Kind}) failed: {reason}", error);
            message.IsUploading = false;
            message.Delivery = Delivery.Failed;
            Notify(false, Helpers.Loc.T("text.mediaCouldntBePrepared", reason));
            chat.Preview = Format.QuotePreview(message);
            chat.PreviewSender = "";
            chat.PreviewGlyph = Format.QuoteGlyph(message);
            chat.Time = message.Time;
            chat.LastActivity = DateTime.Now;
            chat.LastDelivery = message.Delivery;
            Reorder();
            SyncVisible();
        }

        bool Apply(MediaPreparationResult prepared)
        {
            if (prepared.Outcome == MediaPreparationOutcome.Failed)
            {
                FailPreparation(prepared.Reason);
                return false;
            }
            (path, width, height, mime, seconds) = (prepared.Path, prepared.Width, prepared.Height, prepared.Mime, prepared.Seconds);
            if (prepared.Outcome == MediaPreparationOutcome.Transcoded) generatedPath = prepared.Path;
            message.MediaPath = prepared.Path;
            return true;
        }

        try
        {
            if (_core is not null)
            {
                try
                {
                    if (file.Kind == "image")
                    {
                        (path, width, height) = await MediaCompression.PhotoAsync(file.Path, hd, preparation.Token);
                        generatedPath = path;
                        mime = "image/jpeg";
                        seconds = 0;
                        message.MediaPath = path;
                    }
                    else if (file.Kind == "gif")
                    {
                        // Files called .gif are often something else (sites serve WebP or MP4 under that name).
                        if (MediaCompression.Sniff(file.Path) == "mp4")
                        {
                            // A GIF must become MP4, but it still honors the quality the user picked.
                            if (!Apply(await MediaCompression.VideoAsync(file.Path, file.Width, file.Height, file.Seconds,
                                    hd, requireMp4: true, preparation.Token))) return;
                        }
                        else
                        {
                            var gif = await MediaCompression.GifAsync(file.Path, preparation.Token);
                            if (gif is { } animated)
                            {
                                if (!Apply(animated)) return;
                            }
                            else
                            {
                                // One frame: it's a picture, and goes as one.
                                (path, width, height) = await MediaCompression.PhotoAsync(file.Path, hd, preparation.Token);
                                generatedPath = path;
                                mime = "image/jpeg";
                                seconds = 0;
                                kind = "image";
                                message.MediaPath = path;
                            }
                        }
                    }
                    else if (file.Kind == "video")
                    {
                        if (!Apply(await MediaCompression.VideoAsync(file.Path, file.Width, file.Height, file.Seconds,
                                hd, requireMp4: false, preparation.Token))) return;
                    }

                    preparation.Token.ThrowIfCancellationRequested();
                    if (!chat.Messages.Contains(message)) return;   // cancelled (✕) while it was being made smaller
                    // Rebuild the pending row from the bytes actually being sent. This changes
                    // one-frame GIFs to images and updates fitted dimensions/duration/IsGif.
                    var preparedDto = dto with
                    {
                        Kind = kind,
                        Media = new MediaDto(mime, width, height, seconds, null, path),
                        Thumb = thumb,
                    };
                    var fresh = Format.ToMessage(preparedDto, chat.IsGroup);
                    fresh.Delivery = message.Delivery;
                    fresh.IsUploading = message.IsUploading;
                    fresh.AnimateIn = false;
                    var index = chat.Messages.IndexOf(message);
                    if (index < 0) return;
                    chat.Messages[index] = fresh;
                    message = fresh;
                    UpdateRuns(chat);
                }
                catch (OperationCanceledException) when (preparation.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {
                    if (preparation.IsCancellationRequested) return;
                    // Preparation failure is visible and final for this attempt; never send the
                    // original bytes under a MIME or kind that was not verified.
                    FailPreparation(e.Message, e);
                    return;
                }
            }

            // From here the row/core owns the prepared file; cancellation of the upload must not
            // delete a file the core may still be reading.
            keepGenerated = true;
            _core?.SendMedia(chat.Id, path, kind, file.Caption.Trim(), mime, width, height, seconds, file.Thumb, message.Id);

            chat.Preview = Format.QuotePreview(message);
            chat.PreviewSender = "";
            chat.PreviewGlyph = Format.QuoteGlyph(message);
            chat.Time = message.Time;
            chat.LastActivity = DateTime.Now;
            chat.LastDelivery = message.Delivery;
            Reorder();
            SyncVisible();
        }
        finally
        {
            if (!keepGenerated) DiscardGenerated();
            FinishPreparation();
        }
    }

    /// <summary>The uploading bubble's ✕: stops the upload and removes the bubble.</summary>
    public void CancelUpload(Message message)
    {
        if (_selectedChat is not { } chat || !message.IsUploading) return;
        if (_preparationCancellations.Remove(message.Id, out var preparation))
        {
            try { preparation.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        _core?.CancelSend(message.Id);
        chat.Messages.Remove(message);
        RefreshRuns();
    }

    /// <summary>New text for one of your messages; the bubble updates when the core confirms.</summary>
    public void Edit(Message message, string text)
    {
        if (_selectedChat is not { } chat || text.Trim().Length == 0 || text.Trim() == message.Text) return;
        _core?.EditMessage(chat.Id, message.Id, text.Trim());
    }

    /// <summary>
    /// "N unread messages" above the first of them (counting back over incoming messages),
    /// once, when the chat opens with unread messages.
    /// </summary>
    private static void PlaceUnreadDivider(Chat chat)
    {
        RemoveUnreadDivider(chat);
        var unread = chat.UnreadMark;
        chat.UnreadMark = 0;
        if (unread <= 0) return;
        var list = chat.Messages;
        int index = -1, seen = 0;
        for (var i = list.Count - 1; i >= 0 && seen < unread; i--)
        {
            if (list[i].Kind == MessageKind.DateDivider || list[i].IsOutgoing) continue;
            seen++;
            index = i;
        }
        if (index < 0) return;
        // Above the day's divider when the first unread message starts a day.
        if (index > 0 && list[index - 1].Kind == MessageKind.DateDivider) index--;
        list.Insert(index, new Message
        {
            Id = "unread-divider",
            Kind = MessageKind.DateDivider,
            IsUnreadDivider = true,
            Text = unread == 1 ? Helpers.Loc.T("text.oneUnreadMessage") : Helpers.Loc.T("text.unreadMessages", unread),
            Timestamp = list[index].Timestamp,
            UnixTs = list[index].UnixTs,
        });
    }

    private static void RemoveUnreadDivider(Chat chat)
    {
        if (chat.Messages.FirstOrDefault(m => m.IsUnreadDivider) is { } band) chat.Messages.Remove(band);
    }

    /// <summary>Where the open chat's "unread messages" band is (-1: none).</summary>
    public int UnreadDividerIndex
    {
        get
        {
            // Asked once to choose the jump and again on every attempt it makes: a copy of the page
            // per ask (ToList().FindIndex) was a few hundred messages read to find a marker.
            if (_selectedChat is not { } chat) return -1;
            for (var i = 0; i < chat.Messages.Count; i++)
                if (chat.Messages[i].IsUnreadDivider) return i;
            return -1;
        }
    }

    /// <summary>Sends a message that failed again (same pending bubble).</summary>
    public void RetrySend(Message message)
    {
        if (_core is null || _selectedChat is null || message.Delivery != Delivery.Failed) return;
        // A media row has no text-only retry: sending its caption would acknowledge the row from
        // a different DTO kind and drop the attachment. Reattach the file to retry media.
        if (message.Kind != MessageKind.Text || message.HasMedia) return;
        message.Delivery = Delivery.Pending;
        _core.SendText(_selectedChat.Id, message.Text, message.HasReply ? message.ReplyId : null, message.Id);
    }

    private void OnSent(string chatId, string tempId, MessageDto dto)
    {
        if (Find(chatId, tempId) is not { } message) return;
        var kindMatches = message.Kind switch
        {
            MessageKind.Image => dto.Kind == "image",
            MessageKind.Video => dto.Kind is "video" or "gif",
            MessageKind.File => dto.Kind == "document",
            MessageKind.Voice => dto.Kind is "voice" or "audio",
            MessageKind.Sticker => dto.Kind == "sticker",
            _ => true,
        };
        if (message.HasMedia && (!kindMatches || dto.Media is null))
        {
            AppLog.Write($"ignored send acknowledgement for {tempId}: {dto.Kind} does not match {message.Kind}");
            return;
        }
        message.Id = dto.Id;
        message.IsUploading = false;
        if (message.Delivery is Delivery.Pending or Delivery.Failed) message.Delivery = Format.ToDelivery(dto.Status);
    }

    /// <summary>
    /// Your reaction: shown at once, then confirmed (or put back) by the core.
    /// Picking the emoji you already reacted with removes it. Returns true if it was added.
    /// </summary>
    public bool React(Message message, string emoji)
    {
        if (message.AlbumItems is { Count: > 0 } album) message = album[^1];
        if (_selectedChat is not { } chat || message.Kind == MessageKind.DateDivider) return false;
        var remove = message.MyReaction == emoji;
        var others = message.Reactions.ToList();
        if (message.MyReaction.Length > 0) others.Remove(message.MyReaction);
        if (!remove) others.Add(emoji);
        message.Reactions = others;
        message.MyReaction = remove ? "" : emoji;
        _core?.React(chat.Id, message.Id, remove ? "" : emoji);
        return !remove;
    }

    private void OnReceipt(string chatId, IReadOnlyList<string> ids, int status)
    {
        var delivery = Format.ToDelivery(status);
        foreach (var id in ids)
            if (Find(chatId, id) is { Delivery: Delivery.Sent or Delivery.Delivered } m && delivery > m.Delivery)
                m.Delivery = delivery;
        if (_byId.TryGetValue(chatId, out var chat))
            foreach (var album in chat.Messages.Where(m => m.AlbumItems is { Count: > 0 }))
                album.Delivery = album.AlbumItems![^1].Delivery;
    }
}
