#if DEBUG
using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text.Json;
using WhatsAppNative.Services;
using WhatsAppNative.ViewModels;

namespace WhatsAppNative.Helpers;

/// <summary>The outcome of <see cref="FormatTests.Run"/>: a report and counts for a console harness.</summary>
public record FormatTestReport(string Report, int Passed, int Failed);

/// <summary>Fixtures for the real formatters and the app's default/pt-BR resources.
/// No window, core process, network request, or WhatsApp mutation is involved.</summary>
public static class FormatTests
{
    private sealed record Case(string Name, Func<string> Actual, string Expected);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static FormatTestReport Run()
    {
        var lines = new List<string>();
        var passed = 0;
        var failed = 0;
        var previousLanguage = Loc.Language;
        var previousCulture = CultureInfo.CurrentUICulture;
        var previousDefault = CultureInfo.DefaultThreadCurrentUICulture;
        void Check(bool condition, string name, string detail = "")
        {
            lines.Add($"{(condition ? "PASS" : "FAIL")} {name}{(condition || detail.Length == 0 ? "" : ": " + detail)}");
            if (condition) passed++;
            else failed++;
        }
        try
        {
            foreach (var culture in new[] { "en-US", "pt-BR" })
            {
                Loc.Apply(culture);
                foreach (var test in Cases(culture == "pt-BR"))
                {
                    try
                    {
                        var actual = test.Actual();
                        Check(actual == test.Expected, $"{culture} {test.Name}", $"expected '{test.Expected}', got '{actual}'");
                    }
                    catch (Exception ex)
                    {
                        Check(false, $"{culture} {test.Name}", ex.Message);
                    }
                }
            }
            var delta = ResourceKeyDelta();
            Check(delta.Length == 0, "default and pt-BR resource keys match", delta);
            var contract = ChannelJsonContract();
            Check(contract.Length == 0, "Rust channel JSON reaches the C# DTO", contract);
            var mimeLottie = Format.ToMessage(Sticker("application/was", path: "sticker.tgs"), isGroup: false);
            Check(mimeLottie.IsLottieSticker, "Lottie MIME needs no extra metadata");
            var extraLottie = Format.ToMessage(
                Sticker("application/octet-stream", Extra("{\"lottie\":true}"), "sticker.tgs"), isGroup: false);
            Check(extraLottie.IsLottieSticker, "Lottie extra metadata works without the MIME");
            var refreshedLottie = Format.ToMessage(Sticker("", path: null), isGroup: false);
            MainViewModel.PreserveMediaState(refreshedLottie, mimeLottie);
            Check(refreshedLottie.IsLottieSticker && refreshedLottie.MediaPath == mimeLottie.MediaPath,
                "Lottie state and path survive a refresh with missing metadata");
            Check(!Format.ToMessage(Sticker("image/webp"), isGroup: false).IsLottieSticker,
                "an ordinary WebP sticker is not Lottie");
            Check(
                Channel(Preview("Photo", "image", true)) == Channel(Preview("Photo", "image", true)),
                "the channel row cache compares structured previews by value");
        }
        catch (Exception ex)
        {
            Check(false, "fixture harness", ex.Message);
        }
        finally
        {
            Loc.Apply(previousLanguage);
            CultureInfo.CurrentUICulture = previousCulture;
            CultureInfo.DefaultThreadCurrentUICulture = previousDefault;
        }
        lines.Add($"{passed} passed, {failed} failed");
        return new FormatTestReport(string.Join(Environment.NewLine, lines), passed, failed);
    }

    private static IEnumerable<Case> Cases(bool pt)
    {
        string Word(string english, string portuguese) => pt ? portuguese : english;
        yield return new("photo label", () => Format.ChannelSubtitle(Channel(Preview("Photo", "image", true))), Word("Photo", "Foto"));
        yield return new("photo caption stays the sender's words", () => Format.ChannelSubtitle(Channel(Preview("The waterfall", "image", false))), "The waterfall");
        yield return new("video label", () => Format.ChannelSubtitle(Channel(Preview("Video", "video", true))), Word("Video", "Vídeo"));
        yield return new("GIF label", () => Format.ChannelSubtitle(Channel(Preview("GIF", "gif", true))), "GIF");
        yield return new("video note label", () => Format.ChannelSubtitle(Channel(Preview("Video message", "videonote", true))), Word("Video message", "Mensagem de vídeo"));
        yield return new("voice label", () => Format.ChannelSubtitle(Channel(Preview("Voice message", "voice", true))), Word("Voice message", "Mensagem de voz"));
        yield return new("voice duration", () => Format.ChannelSubtitle(Channel(Preview("Voice message", "voice", true, 19))), Word("Voice message (0:19)", "Mensagem de voz (0:19)"));
        yield return new("audio label", () => Format.ChannelSubtitle(Channel(Preview("Audio", "audio", true))), Word("Audio", "Áudio"));
        yield return new("document label", () => Format.ChannelSubtitle(Channel(Preview("Document", "document", true))), Word("Document", "Documento"));
        yield return new("document filename", () => Format.ChannelSubtitle(Channel(Preview("report.pdf", "document", false))), "report.pdf");
        yield return new("sticker label", () => Format.ChannelSubtitle(Channel(Preview("Sticker", "sticker", true))), Word("Sticker", "Figurinha"));
        yield return new("location label", () => Format.ChannelSubtitle(Channel(Preview("Location", "location", true))), Word("Location", "Local"));
        yield return new("contact label", () => Format.ChannelSubtitle(Channel(Preview("Contact", "contact", true))), Word("Contact", "Contato"));
        yield return new("poll label", () => Format.ChannelSubtitle(Channel(Preview("Poll", "poll", true))), Word("Poll", "Enquete"));
        yield return new("poll question gets the row prefix", () => Format.ChannelSubtitle(Channel(Preview("Lunch?", "poll", false))), Word("Poll: Lunch?", "Enquete: Lunch?"));
        yield return new("deleted label", () => Format.ChannelSubtitle(Channel(Preview("This message was deleted", "deleted", true))), Word("This message was deleted", "Esta mensagem foi excluída"));
        yield return new("unknown label", () => Format.ChannelSubtitle(Channel(Preview("Message", "other", true))), Word("Message", "Mensagem"));
        yield return new("text line endings flatten", () => Format.ChannelSubtitle(Channel(Preview("Heavy rain\nexpected", "text", false))), "Heavy rain expected");
        yield return new("empty followed preview falls back to followers", () => Format.ChannelSubtitle(Channel(Preview("", "", false))), Word("219k followers", "219k seguidores"));
        yield return new("zero followers", () => Format.ChannelSubtitle(Channel(Preview("", "", false), followers: 0)), Word("0 followers", "0 seguidores"));
        yield return new("suggested channel ignores a cached preview", () => Format.ChannelSubtitle(Channel(Preview("Photo", "image", true), followed: false, followers: 1)), Word("1 follower", "1 seguidor"));
        yield return new("followers below one thousand", () => Format.FollowersText(999), Word("999 followers", "999 seguidores"));
        yield return new("followers use a compact decimal", () => Format.FollowersText(1_200), Word("1.2k followers", "1.2k seguidores"));
        yield return new("followers use a compact million", () => Format.FollowersText(234_200_000), Word("234.2m followers", "234.2m seguidores"));
    }

    private static JsonElement Extra(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static MessageDto Sticker(string mime, JsonElement? extra = null, string? path = "sticker.webp") =>
        new("sticker-id", false, "sender", "Sender", 1, "sticker", "", null, 0,
            new MediaDto(mime, 512, 512, 0, null, path), null, null, null, false, false, Extra: extra);

    private static PreviewDto Preview(string text, string kind, bool label, int seconds = 0) =>
        new(text, kind, label, Seconds: seconds);

    private static ChannelDto Channel(PreviewDto preview, bool followed = true, long followers = 219_000) =>
        new("channel@newsletter", "Channel", "", followers, false, null, followed, false, 1, preview, 0);

    private static string ChannelJsonContract()
    {
        const string json = "{\"id\":\"channel@newsletter\",\"name\":\"Channel\",\"description\":\"\",\"followers\":7,\"verified\":false,\"followed\":true,\"muted\":false,\"lastTs\":20,\"preview\":{\"text\":\"Photo\",\"kind\":\"image\",\"label\":true},\"unread\":2}";
        try
        {
            var rows = JsonSerializer.Deserialize<List<ChannelDto>>($"[{json}]", Json);
            var preview = rows?.Single().Preview;
            return rows?.Count == 1 && preview is { Text: "Photo", Kind: "image", Label: true }
                ? ""
                : "the structured preview did not bind";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private static string ResourceKeyDelta()
    {
        var manager = new ResourceManager("WhatsAppNative.Resources.Strings", typeof(FormatTests).Assembly);
        var neutral = manager.GetResourceSet(CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: false);
        var portuguese = manager.GetResourceSet(CultureInfo.GetCultureInfo("pt-BR"), createIfNotExists: true, tryParents: false);
        if (neutral is null || portuguese is null) return "a resource set is missing";
        var english = neutral.Cast<DictionaryEntry>().Select(entry => (string)entry.Key).ToHashSet(StringComparer.Ordinal);
        var translated = portuguese.Cast<DictionaryEntry>().Select(entry => (string)entry.Key).ToHashSet(StringComparer.Ordinal);
        var missing = english.Except(translated).Concat(translated.Except(english)).OrderBy(key => key).Take(8).ToArray();
        var requiredMissing = new[] { "text.followers", "text.oneFollower" }.Where(key => !english.Contains(key) || !translated.Contains(key)).ToArray();
        return missing.Length == 0 && requiredMissing.Length == 0
            ? ""
            : $"default {english.Count}, pt-BR {translated.Count}; different: {string.Join(", ", missing)}; required missing: {string.Join(", ", requiredMissing)}";
    }
}
#endif
