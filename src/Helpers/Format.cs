using System.Globalization;
using System.Text.Json;
using WhatsAppNative.Models;
using WhatsAppNative.Services;

namespace WhatsAppNative.Helpers;

/// <summary>Turns core data into what the UI shows, WhatsApp style.</summary>
public static class Format
{
    /// <summary>"820 KB", "2 MB", "1.4 GB", like WhatsApp's file sizes.</summary>
    public static string FileSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.#} GB",
    };

    public static DateTime FromUnix(long seconds) =>
        seconds <= 0 ? DateTime.MinValue : DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime;

    /// <summary>A disappearing-messages timer in words: "Off", "24 hours", "7 days", "90 days".</summary>
    public static string EphemeralText(int seconds) => seconds switch
    {
        <= 0 => Loc.T("settings.off"),
        86_400 => Loc.T("text.twentyFourHours"),
        604_800 => Loc.T("text.sevenDays"),
        7_776_000 => Loc.T("text.ninetyDays"),
        var s when s % 86_400 == 0 => Loc.T("text.days", s / 86_400),
        var s when s >= 3_600 => Loc.T("text.hours", s / 3_600),
        var s => Loc.T("text.minutes", Math.Max(1, s / 60)),
    };

    /// <summary>Settings › Use 24-hour time: "18:27"; off: "6:27 pm".</summary>
    public static bool Use24Hour { get; set; } = true;

    /// <summary>A time of day in the chosen clock.</summary>
    public static string Clock(DateTime local) =>
        Use24Hour ? local.ToString("H:mm", CultureInfo.InvariantCulture) : local.ToString("h:mm tt", CultureInfo.InvariantCulture).ToLowerInvariant();

    /// <summary>A date the way the whole app writes one: day/month/year, "24/09/2026".</summary>
    public static string Date(DateTime local) => local.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    /// <summary>Chat list: "14:05", "Yesterday", "Monday", then the date.</summary>
    public static string ListTime(DateTime local)
    {
        if (local == DateTime.MinValue) return "";
        var today = DateTime.Today;
        if (local.Date == today) return Clock(local);
        if (local.Date == today.AddDays(-1)) return Loc.T("text.yesterday");
        if (local.Date > today.AddDays(-7)) return local.ToString("dddd", CultureInfo.CurrentCulture);
        return Date(local);
    }

    /// <summary>"last seen today at 14:54", "last seen yesterday at 9:02", "last seen 12/09/2026 at 18:30".</summary>
    public static string LastSeen(DateTime local)
    {
        if (local == DateTime.MinValue) return "";
        if (local.Date == DateTime.Today) return Loc.T("text.lastSeenToday", Clock(local));
        if (local.Date == DateTime.Today.AddDays(-1)) return Loc.T("text.lastSeenYesterday", Clock(local));
        return Loc.T("text.lastSeenAt", Date(local), Clock(local));
    }

    /// <summary>Divider between days in a conversation.</summary>
    public static string DayLabel(DateTime local)
    {
        var today = DateTime.Today;
        if (local.Date == today) return Loc.T("text.today");
        if (local.Date == today.AddDays(-1)) return Loc.T("text.yesterday");
        if (local.Date > today.AddDays(-7)) return local.ToString("dddd", CultureInfo.CurrentCulture);
        return Date(local);
    }

    public static string PreviewGlyph(string kind) => kind switch
    {
        "image" or "viewonce" => Glyphs.Photo,
        "video" or "gif" => Glyphs.Video,
        "voice" or "audio" => Glyphs.Mic,
        "document" => Glyphs.Document,
        "location" => Glyphs.Location,
        "contact" => Glyphs.Contact,
        "poll" => Glyphs.Poll,
        "call" => Glyphs.Phone,
        _ => "",
    };

    /// <summary>One line about a message for a chat row, a quote or a pin banner ("Photo", the text,
    /// the file name...). A label is the app's word, not the sender's, so it is said here; a caption
    /// is the sender's, and passes through untouched. A call is the one label that comes as a
    /// sentence ("Voice call"), so it is worded before that pass-through; a notice is the app's
    /// words too, so its sentence is said here, and one this version doesn't know — or a row written
    /// before notices carried a key — keeps the English the core wrote. A row puts its own "Poll:"
    /// in front of a question; a quote shows the question and nothing else.</summary>
    public static string PreviewLine(PreviewDto preview, bool inRow = true) => preview.Kind switch
    {
        "system" => NoticeLine(preview.Notice),
        "call" when preview.Text.Length > 0 => CallTitle(preview.Text),
        "poll" when inRow && !preview.Label && preview.Text.Length > 0 => $"{Loc.T("text.poll")}: {preview.Text}",
        _ when !preview.Label => preview.Text,
        "image" => Loc.T("text.photo"),
        "video" => Loc.T("text.video"),
        "gif" => "GIF",
        "videonote" => Loc.T("text.videoMessage"),
        "voice" => preview.Seconds > 0 ? Loc.T("text.voiceMessageDuration", Duration(TimeSpan.FromSeconds(preview.Seconds))) : Loc.T("text.voiceMessage"),
        "audio" => Loc.T("text.audio"),
        "document" => Loc.T("text.document"),
        "sticker" => Loc.T("text.sticker"),
        "location" => Loc.T("text.location"),
        "contact" => Loc.T("text.contact"),
        "poll" => Loc.T("text.poll"),
        "deleted" => Loc.T("text.thisMessageWasDeleted"),
        "viewonce" => ViewOnceNoun(preview.Text),
        _ => Loc.T("text.message"),
    };

    /// <summary>A channel row's second line: its newest post in the app's language, or its followers
    /// when there is no post to show. Suggested channels always show followers, even if a cached
    /// projection happens to carry a preview.</summary>
    public static string ChannelSubtitle(ChannelDto channel)
    {
        var line = channel.Followed ? PreviewLine(channel.Preview).ReplaceLineEndings(" ") : "";
        return line.Length > 0 ? line : FollowersText(channel.Followers);
    }

    /// <summary>
    /// One line of a chat's text export, WhatsApp's way: what the row would say, except that an
    /// attachment names itself in angle brackets ("&lt;Photo&gt; the beach", "&lt;Boarding pass.png&gt;").
    /// </summary>
    public static string ExportBody(PreviewDto preview) => preview.Kind switch
    {
        "poll" => preview.Text.Length > 0 ? $"<{Loc.T("text.poll")}> {preview.Text}" : $"<{Loc.T("text.poll")}>",
        "viewonce" => $"<{Loc.T("text.viewOnce")}{(preview.Text.Length > 0 ? " " + preview.Text : "")}>",
        "text" or "system" or "call" or "deleted" => PreviewLine(preview),
        _ => What(preview),
    };

    /// <summary>An attachment for the export: its label, and any caption after it.</summary>
    private static string What(PreviewDto preview)
    {
        var label = preview.Label ? PreviewLine(preview)
                  : preview.Kind == "document" ? preview.Text
                  : PreviewLine(preview with { Label = true, Text = "" });
        return preview.Text.Length > 0 && !preview.Label ? $"<{label}> {preview.Text}" : $"<{label}>";
    }

    /// <summary>
    /// A message's own line in the shape a preview from the core comes in, so that one table above
    /// words both: its words, or what its kind names itself with when it has none.
    /// </summary>
    public static PreviewDto PreviewOf(Message m) => m.Kind switch
    {
        MessageKind.Image => new(m.Text, "image", Label: !m.HasText),
        MessageKind.Sticker => new("", "sticker", Label: true),
        MessageKind.Voice when m.IsVoiceNote => new("", "voice", Label: true, Seconds: m.Seconds),
        MessageKind.Voice => new("", "audio", Label: true),
        MessageKind.File => new(m.FileName, "document", Label: m.FileName.Length == 0),
        MessageKind.Video when m.IsGif => new("", "gif", Label: true),
        MessageKind.Video when m.IsVideoNote => new("", "videonote", Label: true),
        MessageKind.Video => new(m.Text, "video", Label: !m.HasText),
        MessageKind.Location => new(m.PlaceTitle, "location", Label: false),
        MessageKind.Contact => new(m.ContactTitle, "contact", Label: false),
        MessageKind.Poll => new(m.Text, "poll", Label: false),
        _ => new(m.Text, "text", Label: false),
    };

    /// <summary>
    /// The noun a view-once message names itself with, in the user's language. The warning puts it
    /// in front ("Foto de visualização única"), so no article is needed and none of the agreement
    /// that Portuguese would then demand of "uma foto" against "um vídeo".
    /// </summary>
    private static string ViewOnceNoun(string noun) => noun switch
    {
        "video" => Loc.T("text.video"),
        "voice message" => Loc.T("text.voiceMessage"),
        // "text" is what the message named itself with; "message" is what the phone held back.
        "text" or "message" => Loc.T("text.message"),
        _ => Loc.T("text.photo"),
    };

    /// <summary>
    /// A notice's sentence, and the id it is. A notice is the app's voice and not somebody's, so it
    /// carries no words: the core says which sentence it is (an id the app's own words are filed
    /// under) and who it names, and the app says it in the language it runs in.
    /// </summary>
    private static (string Sentence, string Key) Notice(MessageDto dto)
    {
        var (key, args) = NoticeOf(NoticeIn(dto.Extra));
        return (Loc.Try(key) is { } sentence ? Fill(sentence, args) : Loc.T("text.message"), key);
    }

    /// <summary>
    /// A notice's sentence in the user's language. An id this build has no words for — a core newer
    /// than the app — says "Message" rather than showing somebody a key.
    /// </summary>
    private static string NoticeLine(JsonElement? notice)
    {
        var (key, args) = NoticeOf(notice);
        return Loc.Try(key) is { } sentence ? Fill(sentence, args) : Loc.T("text.message");
    }

    /// <summary>The notice a message's extras carry, or null for a row that carries none.</summary>
    private static JsonElement? NoticeIn(JsonElement? extra) =>
        extra is { ValueKind: JsonValueKind.Object } blob && blob.TryGetProperty("notice", out var notice)
            ? notice
            : null;

    /// <summary>Which sentence a notice is, and the arguments it names: {key, args}.</summary>
    private static (string Key, Dictionary<string, string> Args) NoticeOf(JsonElement? notice)
    {
        if (notice is not { ValueKind: JsonValueKind.Object } sentence
            || !sentence.TryGetProperty("key", out var key) || key.GetString() is not { Length: > 0 } id)
            return ("", []);
        var args = new Dictionary<string, string>();
        if (sentence.TryGetProperty("args", out var named) && named.ValueKind == JsonValueKind.Object)
        {
            foreach (var arg in named.EnumerateObject())
            {
                args[arg.Name] = ArgWords(arg.Value);
            }
        }
        return (id, args);
    }

    /// <summary>
    /// One of a notice's arguments, in the words the app would say it with: a name, a list of names,
    /// or a timer's length. The sentinel the core sends where it means you is the app's "You".
    /// </summary>
    private static string ArgWords(JsonElement arg) => arg.ValueKind switch
    {
        JsonValueKind.Array => string.Join(", ", arg.EnumerateArray().Select(ArgWords)),
        JsonValueKind.Number when arg.TryGetUInt32(out var seconds) => DurationWords(seconds),
        JsonValueKind.String => arg.GetString() is { } name ? Name(name) : "",
        _ => "",
    };

    /// <summary>
    /// A toast's sentence, in the language the app runs in. The core names the sentence (a key the
    /// app's own words are filed under) and hands over what goes in it, so a failure is worded here
    /// rather than there. Null when this build has no words for the key: an app older than its core
    /// says nothing rather than showing somebody a key.
    /// </summary>
    public static string? NoticeSentence(string key, IReadOnlyDictionary<string, string>? args) =>
        Loc.Try(key) is { } sentence
            ? args is { Count: > 0 }
                ? Placeholder.Replace(sentence, m => args.TryGetValue(m.Groups[1].Value, out var value) ? ArgWord(m.Groups[1].Value, value) : m.Value)
                : sentence
            : null;

    /// <summary>
    /// The words an argument stands for where the core can only name the thing it means: the action
    /// it tried ("archive", "unfollow") or the kind of attachment ("photo", "voice"). Everything
    /// else — a name, a number, a phone — is said as it came.
    /// </summary>
    private static string ArgWord(string name, string value) => name switch
    {
        "action" => Loc.Try("verb." + value) ?? value,
        "what" => Loc.Try("noun." + value) ?? value,
        _ => value,
    };

    /// <summary>
    /// A notice's sentence with its arguments in place. The arguments are named ({who}, {names},
    /// {when}), so a language may put them in the order it needs, and one pass means a name that
    /// happens to look like another placeholder is left alone.
    /// </summary>
    private static string Fill(string sentence, Dictionary<string, string> args) =>
        Placeholder.Replace(sentence, m => args.GetValueOrDefault(m.Groups[1].Value) ?? m.Value);

    private static readonly System.Text.RegularExpressions.Regex Placeholder = new(@"\{(\w+)\}");

    /// <summary>Where a name means you: the core sends this, since "You" written there would be English.</summary>
    private const string Self = "self";

    /// <summary>Where a name means somebody the core can't name.</summary>
    private const string Someone = "someone";

    /// <summary>
    /// A name as the core sent it, in the user's words: it says "self" where it means you and
    /// "someone" where it has no name, and either way the app has the word for it.
    /// </summary>
    public static string Name(string name) => name switch
    {
        Self => Loc.T("text.you"),
        Someone => Loc.T("text.someone"),
        _ => name,
    };

    /// <summary>A timer's length in the user's words ("24 hours", "3 hours").</summary>
    private static string DurationWords(uint seconds) => seconds switch
    {
        86_400 => Loc.T("text.twentyFourHours"),
        604_800 => Loc.T("text.sevenDays"),
        7_776_000 => Loc.T("text.ninetyDays"),
        _ when seconds % 86_400 == 0 => Loc.T("text.days", seconds / 86_400),
        _ when seconds >= 3_600 => Loc.T("text.hours", seconds / 3_600),
        _ => Loc.T("text.minutes", Math.Max(1u, seconds / 60)),
    };

    /// <summary>Text with mentions as plain "@Name" (the markers and who they point at dropped).</summary>
    public static string PlainMentions(string text)
    {
        if (text.IndexOf('⁨') < 0) return text;
        var sb = new System.Text.StringBuilder(text.Length);
        var hidden = false;
        foreach (var c in text)
        {
            if (c == '⁨') continue;
            if (c == '⁣') { hidden = true; continue; }
            if (c == '⁩') { hidden = false; continue; }
            if (!hidden) sb.Append(c);
        }
        return sb.ToString();
    }

    public static string QuotePreview(Message m) => PlainMentions(PreviewLine(PreviewOf(m), inRow: false));

    public static string QuoteGlyph(Message m) => m.Kind switch
    {
        MessageKind.Image => Glyphs.Photo,
        MessageKind.Voice => Glyphs.Mic,
        MessageKind.File => Glyphs.Document,
        MessageKind.Video => Glyphs.Video,
        MessageKind.Location => Glyphs.Location,
        MessageKind.Contact => Glyphs.Contact,
        MessageKind.Poll => Glyphs.Poll,
        _ => "",
    };

    public static Delivery ToDelivery(int status) => status switch
    {
        3 => Delivery.Read,
        2 => Delivery.Delivered,
        _ => Delivery.Sent,
    };

    /// <summary>
    /// Every kind gets its own bubble: pictures, stickers, voice notes and audio, videos and
    /// GIFs, documents, locations (map snapshot), contact cards, polls, link previews and
    /// WhatsApp's notices. Media sent before this PC stored download details shows as a
    /// labelled line until the phone fills them in.
    /// </summary>
    public static Message ToMessage(MessageDto dto, bool isGroup)
    {
        var message = Build(dto, isGroup);
        if (dto.Extra is { ValueKind: JsonValueKind.Object } extra) AddDetails(message, extra);
        return message;
    }

    /// <summary>What <c>extra</c> carries per kind (core/src/protocol.rs, MessageDto).</summary>
    private static void AddDetails(Message m, JsonElement x)
    {
        static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        static double Num(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

        switch (m.Kind)
        {
            case MessageKind.Location:
                m.Latitude = Num(x, "lat");
                m.Longitude = Num(x, "lng");
                m.PlaceName = Str(x, "name");
                m.PlaceAddress = Str(x, "address");
                m.IsLiveLocation = Bool(x, "live");
                break;
            case MessageKind.Contact when x.TryGetProperty("contacts", out var cards) && cards.ValueKind == JsonValueKind.Array:
                m.Contacts = cards.EnumerateArray()
                    .Select(c => new ContactCard(Str(c, "name"),
                        c.TryGetProperty("phones", out var ph) && ph.ValueKind == JsonValueKind.Array
                            ? ph.EnumerateArray().Select(p => p.GetString() ?? "").Where(p => p.Length > 0).ToList()
                            : []))
                    .ToList();
                break;
            case MessageKind.Poll when x.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Array:
                m.PollMulti = Bool(x, "multi");
                m.PollHideVoters = Bool(x, "hideVoters");
                var voters = new Dictionary<string, List<string>>();
                var counts = new Dictionary<string, int>();
                if (x.TryGetProperty("votes", out var votes) && votes.ValueKind == JsonValueKind.Array)
                    foreach (var v in votes.EnumerateArray())
                    {
                        voters[Str(v, "name")] = v.TryGetProperty("voters", out var who) && who.ValueKind == JsonValueKind.Array
                            ? who.EnumerateArray().Select(w => w.GetString() ?? "").ToList()
                            : [];
                        if (v.TryGetProperty("count", out var c) && c.ValueKind == JsonValueKind.Number)
                            counts[Str(v, "name")] = (int)c.GetDouble();
                    }
                var mine = x.TryGetProperty("mine", out var my) && my.ValueKind == JsonValueKind.Array
                    ? my.EnumerateArray().Select(o => o.GetString() ?? "").ToHashSet()
                    : [];
                m.PollOptions = PollOptions(m, options.EnumerateArray().Select(o => o.GetString() ?? "").ToList(), voters, mine, m.PollHideVoters ? counts : null);
                break;
            case MessageKind.Text when x.TryGetProperty("link", out var link) && link.ValueKind == JsonValueKind.Object:
                m.LinkUrl = Str(link, "url");
                m.LinkTitle = Str(link, "title");
                m.LinkDescription = Str(link, "description");
                break;
            case MessageKind.Video:
                m.IsVideoNote = Bool(x, "note");
                break;
            case MessageKind.File:
                m.Pages = (int)Num(x, "pages");
                break;
        }
    }

    /// <summary>Options with their voters; bars are each option's share of everyone who voted.
    /// A poll that hides its voters passes counts instead: the bars use them and no names show.</summary>
    public static List<PollOption> PollOptions(Message owner, IReadOnlyList<string> names,
                                               IReadOnlyDictionary<string, List<string>> voters, IReadOnlySet<string> mine,
                                               IReadOnlyDictionary<string, int>? counts = null)
    {
        var total = counts is not null ? counts.Values.Sum() : voters.Values.SelectMany(v => v).Distinct().Count();
        return names.Select(name =>
        {
            var who = voters.TryGetValue(name, out var list) ? list : [];
            var count = counts is not null && counts.TryGetValue(name, out var n) ? n : who.Count;
            return new PollOption
            {
                Owner = owner,
                Name = name,
                Voters = who,
                Selected = mine.Contains(name),
                Fraction = total > 0 ? (double)count / total : 0,
                VoteCount = count,
            };
        }).ToList();
    }

    /// <summary>How long a call lasted, in words: "21 seconds", "1 minute", "12 minutes", "1 hour 5 minutes".</summary>
    public static string CallLength(long seconds)
    {
        static string Some(long n, string unit) => n == 1 ? $"1 {unit}" : $"{n} {unit}s";
        if (seconds < 60) return Some(Math.Max(seconds, 1), "second");
        var minutes = (seconds + 30) / 60;
        return minutes < 60 ? Some(minutes, "minute") : minutes % 60 == 0 ? Some(minutes / 60, "hour") : $"{Some(minutes / 60, "hour")} {Some(minutes % 60, "minute")}";
    }

    /// <summary>A call card's details from the core's {call: {video, result, duration}}: video, missed, the line under the heading.</summary>
    private static (bool Video, bool Missed, string Detail) CallCard(MessageDto dto)
    {
        if (dto.Kind != "call") return (false, false, "");
        var (video, missed) = CallFacts(dto.Text);
        var (result, duration) = (missed ? "missed" : "connected", 0L);
        if (dto.Extra is { ValueKind: JsonValueKind.Object } extra && extra.TryGetProperty("call", out var call))
        {
            if (call.TryGetProperty("video", out var v)) video = v.ValueKind == JsonValueKind.True;
            if (call.TryGetProperty("result", out var r)) result = r.GetString() ?? result;
            if (call.TryGetProperty("duration", out var d) && d.TryGetInt64(out var s)) duration = s;
        }
        var detail = result switch
        {
            "connected" when duration > 0 => CallLength(duration),
            "connected" => "",
            "missed" => Loc.T("text.notAnswered"),
            "rejected" => Loc.T("text.declined"),
            "elsewhere" => Loc.T("text.answeredOnAnotherDevice"),
            "failed" => Loc.T("text.couldntConnect"),
            _ => Loc.T("text.noAnswer"),
        };
        return (video, result == "missed", detail);
    }

    /// <summary>
    /// What a call's text says it was. The core heads a call with one of WhatsApp's own four
    /// titles ("Voice call", "Video call", "Missed voice call", "Missed video call") and writes it
    /// into the message, so the two facts have to come back out of it — which is a fixed
    /// vocabulary, not somebody's words, and the only place they are written down in this app.
    /// </summary>
    private static (bool Video, bool Missed) CallFacts(string title) =>
        (title.Contains("ideo", StringComparison.Ordinal), title.StartsWith("Missed", StringComparison.Ordinal));

    /// <summary>
    /// A call's heading in the user's language: "Ligação de voz", "Videochamada perdida". Every
    /// other label the core sends is worded by the app, and a call's title is a label too — it
    /// looked like a caption only because it arrives as a whole sentence, which is why the chat
    /// list and a quote of a call used to show it in English.
    /// </summary>
    public static string CallTitle(string title)
    {
        if (title.Length == 0) return "";
        var (video, missed) = CallFacts(title);
        return CallTitle(video, missed);
    }

    /// <inheritdoc cref="CallTitle(string)"/>
    public static string CallTitle(bool video, bool missed) => (missed, video) switch
    {
        (true, true) => Loc.T("text.missedVideoCall"),
        (true, false) => Loc.T("text.missedVoiceCall"),
        (false, true) => Loc.T("text.videoCall"),
        _ => Loc.T("text.voiceCall"),
    };

    /// <summary>A channel's audience in the app's language, with the same compact count as its rows.</summary>
    public static string FollowersText(long followers) => followers == 1
        ? Loc.T("text.oneFollower")
        : Loc.T("text.followers", Compact(followers));

    /// <summary>"430", "1.2k", "219k", "234.2m": counts the way WhatsApp shortens them.</summary>
    public static string Compact(long n) => n switch
    {
        < 1000 => n.ToString(CultureInfo.InvariantCulture),
        < 100_000 => (n / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + "k",
        < 1_000_000 => (n / 1000).ToString(CultureInfo.InvariantCulture) + "k",
        _ => (n / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "m",
    };

    /// <summary>
    /// What makes two spellings the same emoji. An emoji's spellings differ only in the invisible
    /// marks that say "draw as a picture" (U+FE0F) or "as text" (U+FE0E), which senders include
    /// or leave out (a heart, a keycap, inside joined ones like the rainbow flag too): without
    /// them, and in one Unicode form, the same emoji is the same string. Skin tones stay apart:
    /// those are different emoji.
    /// </summary>
    public static string EmojiKey(string emoji) =>
        emoji.Trim().Normalize(System.Text.NormalizationForm.FormC).Replace("\uFE0F", "").Replace("\uFE0E", "");

    /// <summary>A channel post's reactions from the core's {channel: {reactions: [[emoji, count]…]}}: the four most used and the total.</summary>
    private static (string Summary, List<(string Emoji, long Count)> All, string Forwards, string Mine) ChannelCounts(MessageDto dto)
    {
        if (dto.Extra is not { ValueKind: JsonValueKind.Object } extra || !extra.TryGetProperty("channel", out var channel)) return ("", [], "", "");
        var mine = channel.TryGetProperty("mine", out var own) ? own.GetString() ?? "" : "";
        var forwards = channel.TryGetProperty("forwards", out var f) && f.TryGetInt64(out var times) && times > 0 ? Compact(times) : "";
        if (!channel.TryGetProperty("reactions", out var list) || list.ValueKind != JsonValueKind.Array) return ("", [], forwards, mine);
        var counts = list.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.Array && r.GetArrayLength() == 2)
            .Select(r => (Emoji: r[0].GetString() ?? "", Count: r[1].TryGetInt64(out var n) ? n : 0)).Where(r => r.Count > 0)
            // The same emoji arrives written two ways (with and without its "as a picture" mark): one entry, counted together.
            .GroupBy(r => EmojiKey(r.Emoji))
            // Shown in its full spelling when one of them has it (that's the one every font draws as a picture).
            .Select(g => (Emoji: g.OrderByDescending(r => r.Emoji.Contains('\uFE0F')).ThenByDescending(r => r.Count).First().Emoji, Count: g.Sum(r => r.Count)))
            .OrderByDescending(r => r.Count).ToList();
        return (counts.Count == 0 ? "" : $"{string.Concat(counts.Take(4).Select(r => r.Emoji))} {Compact(counts.Sum(r => r.Count))}", counts, forwards, mine);
    }

    private static Message Build(MessageDto dto, bool isGroup)
    {
        var when = FromUnix(dto.Ts);
        var media = dto.Media;
        var callCard = CallCard(dto);
        var channel = ChannelCounts(dto);

        Message Make(MessageKind kind, string text = "", string fileName = "", string fileDetails = "",
                     double width = 300, double height = 200, string noticeKey = "")
        {
            // A notice about disappearing messages opens with the timer's icon and ends in a link to
            // that page; the id it carries says so.
            var timerNotice = noticeKey.StartsWith("notice.timer", StringComparison.Ordinal);
            return new()
            {
                Id = dto.Id,
                Kind = kind,
                IsOutgoing = dto.FromMe,
                Timestamp = when,
                UnixTs = dto.Ts,
                Time = Clock(when),
                Delivery = dto.FromMe ? ToDelivery(dto.Status) : Delivery.None,
                SenderName = isGroup && !dto.FromMe ? dto.SenderName : "",
                Sender = isGroup && !dto.FromMe ? dto.Sender : "",
                SenderAvatar = dto.Avatar,
                SenderPhone = isGroup && !dto.FromMe ? dto.Phone ?? "" : "",
                Text = text,
                FileName = fileName,
                FileDetails = fileDetails,
                HasMedia = media is not null,
                MediaPath = media?.Path,
                MediaWidth = width,
                MediaHeight = height,
                Seconds = media?.Seconds ?? 0,
                Waveform = media?.Waveform ?? [],
                ReplyId = dto.Reply?.Id ?? "",
                ReplyName = dto.Reply?.SenderName ?? "",
                ReplyPreview = dto.Reply is { } quote ? PreviewLine(quote.Preview) : "",
                ReplyGlyph = PreviewGlyph(dto.Reply?.Preview?.Kind ?? ""),
                ReplyFromMe = dto.Reply?.FromMe ?? false,
                ReplyThumb = dto.Reply?.Thumb,
                Reactions = dto.Reactions ?? [],
                MyReaction = dto.MyReaction ?? channel.Mine,
                Starred = dto.Starred,
                Edited = dto.Edited,
                Forwarded = dto.Forwarded,
                IsDeleted = dto.Kind == "deleted",
                IsViewOnce = dto.Kind == "viewonce",
                Thumb = dto.Thumb,
                IsVoiceNote = dto.Kind != "audio",
                IsGif = dto.Kind == "gif",
                IsAudioSticker = dto.Kind == "sticker"
                    && dto.Extra is { ValueKind: JsonValueKind.Object } sticker
                    && sticker.TryGetProperty("audio", out var audio)
                    && audio.ValueKind == JsonValueKind.True,
                IsLottieSticker = dto.Kind == "sticker"
                    && (string.Equals(media?.Mime, "application/was", StringComparison.OrdinalIgnoreCase)
                        || dto.Extra is { ValueKind: JsonValueKind.Object } lottieSticker
                            && lottieSticker.TryGetProperty("lottie", out var lottie)
                            && lottie.ValueKind == JsonValueKind.True),
                ReactionSummary = channel.Summary,
                PostReactions = channel.All,
                ForwardCount = channel.Forwards,
                IsPost = dto.Extra is { ValueKind: JsonValueKind.Object } post && post.TryGetProperty("channel", out _),
                CallVideo = callCard.Video,
                CallMissed = callCard.Missed,
                CallDetail = callCard.Detail,
                IsTimerNotice = timerNotice,
                NoticeLink = timerNotice ? " " + Loc.T("text.changeTimer") : "",
            };
        }

        switch (dto.Kind)
        {
            case "image" when media is not null:
                var (w, h) = Fit(media.Width, media.Height, maxWidth: 300, maxHeight: 360);
                return Make(MessageKind.Image, dto.Text, width: w, height: h);
            case "sticker" when media is not null:
                return Make(MessageKind.Sticker, width: 150, height: 150);
            case "voice" or "audio" when media is not null:
                return Make(MessageKind.Voice);
            case "document":
                var name = string.IsNullOrEmpty(dto.FileName) ? Loc.T("text.document") : dto.FileName;
                var ext = Path.GetExtension(name).TrimStart('.').ToUpperInvariant();
                return Make(MessageKind.File, dto.Text, name, ext.Length > 0 ? ext : Loc.T("text.document"));
            case "video" or "gif" when media is not null || dto.Thumb is not null:
                var note = dto.Extra is { ValueKind: JsonValueKind.Object } x && x.TryGetProperty("note", out var n) && n.ValueKind == JsonValueKind.True;
                var (vw, vh) = note ? (240, 240) : Fit(media?.Width ?? 0, media?.Height ?? 0, maxWidth: 300, maxHeight: 360);
                return Make(MessageKind.Video, dto.Text, width: vw, height: vh);
            case "location" when dto.Extra is not null:
                return Make(MessageKind.Location, dto.Text, width: 300, height: 150);
            case "contact" when dto.Extra is not null:
                return Make(MessageKind.Contact, dto.Text);
            case "poll" when dto.Extra is not null:
                return Make(MessageKind.Poll, dto.Text);
            case "system":
                var notice = Notice(dto);
                return Make(MessageKind.System, notice.Sentence, noticeKey: notice.Key);
            case "call":
                // The heading is the app's to word, as the card's details already are; the core's
                // own English title stays what CallCard reads the two facts out of.
                return Make(MessageKind.Call, CallTitle(callCard.Video, callCard.Missed));
        }

        var label = dto.Kind switch
        {
            "text" => dto.Text,
            "image" => Label("📷", Loc.T("text.photo"), dto.Text),
            "video" => Label("🎥", Loc.T("text.video"), dto.Text),
            "gif" => Label("🎞️", "GIF", dto.Text),
            "voice" => $"🎤 {Loc.T("text.voiceMessage")}",
            "audio" => $"🎵 {Loc.T("text.audio")}",
            "sticker" => $"💟 {Loc.T("text.sticker")}",
            "location" => Label("📍", Loc.T("text.location"), dto.Text),
            "contact" => Label("👤", Loc.T("text.contact"), dto.Text),
            "poll" => Label("📊", Loc.T("text.poll"), dto.Text),
            // WhatsApp never gives a view-once photo, video, voice message or text to a linked device: its
            // own desktop app says the same in its place.
            "viewonce" => Loc.T(dto.FromMe ? "text.youSentAViewOnce" : "text.youReceivedAViewOnce", ViewOnceNoun(dto.Text)),
            "deleted" => Loc.T(dto.FromMe ? "text.youDeletedThisMessage" : "text.thisMessageWasDeleted"),
            _ => dto.Text.Length > 0 ? dto.Text : Loc.T("text.unsupportedMessage"),
        };
        return Make(MessageKind.Text, label);
    }

    /// <summary>Scales a picture into the bubble keeping its proportions (unknown size: 300x200).</summary>
    private static (double Width, double Height) Fit(int width, int height, double maxWidth, double maxHeight)
    {
        if (width <= 0 || height <= 0) return (maxWidth, 200);
        var scale = Math.Min(maxWidth / width, maxHeight / height);
        return (Math.Max(160, Math.Round(width * scale)), Math.Max(100, Math.Round(height * scale)));
    }

    private static string Label(string emoji, string name, string caption) =>
        caption.Length > 0 ? $"{emoji} {caption}" : $"{emoji} {name}";

    /// <summary>"0:07", "1:23", "1:02:03".</summary>
    public static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : $"{(int)t.TotalMinutes}:{t.Seconds:00}";
}