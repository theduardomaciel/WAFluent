using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace WhatsAppNative.Helpers;

/// <summary>
/// A release's notes as paragraphs of a RichTextBlock. GitHub keeps them as Markdown, and the notes
/// this fork's release workflow writes (`.github/workflows/release.yml`) use a small part of it:
/// headings, bullets and numbered steps, bold, inline code, links and a quoted warning. That is what
/// this reads — a Markdown engine for one window of text would be a dependency for no more than this.
/// </summary>
public static class Markdown
{
    /// <summary>Replaces everything in <paramref name="target"/> with the document <paramref name="markdown"/> describes.</summary>
    public static void Fill(RichTextBlock target, string? markdown)
    {
        target.Blocks.Clear();
        var lines = (markdown ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var paragraph = new List<string>();       // the plain lines being gathered into one paragraph
        string? quoteLabel = null;                // a "[!WARNING]" line waits here for the words it introduces

        void Flush()
        {
            if (paragraph.Count == 0) return;
            var text = string.Join(' ', paragraph.Select(line => line.Trim()));
            paragraph.Clear();
            var block = Block(marginBottom: 8);
            Inlines(block, text);
            target.Blocks.Add(block);
        }

        foreach (var line in lines)
        {
            var trimmed = line.Trim();

            if (trimmed.Length == 0)
            {
                Flush();
                continue;
            }

            if (trimmed.StartsWith('#'))
            {
                Flush();
                var depth = trimmed.TakeWhile(c => c == '#').Count();
                var text = trimmed[depth..].Trim();
                var heading = Block(marginBottom: depth <= 2 ? 6 : 4, marginTop: depth <= 1 ? 4 : 10, size: depth switch { 1 => 20, 2 => 16, _ => 14 });
                heading.FontWeight = FontWeights.SemiBold;
                Inlines(heading, text);
                target.Blocks.Add(heading);
                continue;
            }

            if (trimmed.StartsWith('>'))
            {
                Flush();
                var text = trimmed[1..].Trim();
                // "[!WARNING]" and friends name the block that follows; the words are the sentence after it.
                if (text.StartsWith("[!") && text.EndsWith(']'))
                {
                    var name = text[2..^1].ToLowerInvariant();
                    quoteLabel = name switch
                    {
                        "warning" => Loc.T("update.quote.warning"),
                        "note" => Loc.T("update.quote.note"),
                        "important" => Loc.T("update.quote.important"),
                        "tip" => Loc.T("update.quote.tip"),
                        "caution" => Loc.T("update.quote.warning"),
                        _ => "",
                    };
                    continue;
                }
                var quote = Block(marginBottom: 8, indent: 12);
                quote.Foreground = Themed.Brush("TextFillColorSecondaryBrush");
                if (quoteLabel is { Length: > 0 } label)
                {
                    quote.Inlines.Add(new Run { Text = label + ": ", FontWeight = FontWeights.SemiBold });
                    quoteLabel = null;
                }
                Inlines(quote, text);
                if (quote.Inlines.Count > 0) target.Blocks.Add(quote);
                continue;
            }

            if (trimmed.StartsWith("- ") || trimmed.StartsWith("* ") || trimmed.StartsWith("+ "))
            {
                Flush();
                var bullet = Block(marginBottom: 4, indent: 16);
                bullet.Inlines.Add(new Run { Text = "•  " });
                Inlines(bullet, trimmed[2..].Trim());
                target.Blocks.Add(bullet);
                continue;
            }

            // A numbered step keeps the number it was written with: the install steps are counted from 1.
            var digits = trimmed.TakeWhile(char.IsAsciiDigit).Count();
            if (digits > 0 && digits < trimmed.Length && trimmed[digits] == '.' && trimmed.Length > digits + 1 && trimmed[digits + 1] == ' ')
            {
                Flush();
                var step = Block(marginBottom: 4, indent: 18);
                step.Inlines.Add(new Run { Text = trimmed[..(digits + 1)] + " " });
                Inlines(step, trimmed[(digits + 2)..].Trim());
                target.Blocks.Add(step);
                continue;
            }

            paragraph.Add(trimmed);
        }
        Flush();
    }

    /// <summary>A paragraph with the room it takes: below itself, above itself, and beside a hanging bullet.</summary>
    private static Paragraph Block(double marginBottom = 0, double marginTop = 0, double size = 14, double indent = 0)
    {
        var block = new Paragraph
        {
            FontSize = size,
            LineHeight = size * 1.5,
            Margin = new Thickness(indent, marginTop, 0, marginBottom),
        };
        if (indent > 0) block.TextIndent = -indent;   // a wrapped line starts under the text, not under the bullet
        return block;
    }

    /// <summary>
    /// The line's words, with the three things the notes use inside a line: **bold**, `code` and
    /// [text](url). A marker without its pair is left as it was typed, which is how a commit subject
    /// with a stray asterisk still reads.
    /// </summary>
    private static void Inlines(Paragraph paragraph, string text)
    {
        var at = 0;
        while (at < text.Length)
        {
            if (text.AsSpan(at).StartsWith("**") && text.IndexOf("**", at + 2, StringComparison.Ordinal) is var bold && bold > at)
            {
                paragraph.Inlines.Add(new Run { Text = text[(at + 2)..bold], FontWeight = FontWeights.SemiBold });
                at = bold + 2;
                continue;
            }

            if (text[at] == '`' && text.IndexOf('`', at + 1) is var code && code > at)
            {
                paragraph.Inlines.Add(new Run { Text = text[(at + 1)..code], FontFamily = Mono });
                at = code + 1;
                continue;
            }

            if (text[at] == '[' && text.IndexOf("](", at, StringComparison.Ordinal) is var close && close > at
                && text.IndexOf(')', close + 2) is var end && end > close)
            {
                var label = text[(at + 1)..close];
                var target = text[(close + 2)..end].Trim();
                if (Uri.TryCreate(target, UriKind.Absolute, out var uri))
                {
                    var link = new Hyperlink { NavigateUri = uri };
                    link.Inlines.Add(new Run { Text = label.Length > 0 ? label : target });
                    paragraph.Inlines.Add(link);
                }
                else
                {
                    paragraph.Inlines.Add(new Run { Text = label.Length > 0 ? label : target });
                }
                at = end + 1;
                continue;
            }

            // Everything up to the next marker is one run: a paragraph of plain words is added in one go.
            var next = at + 1;
            while (next < text.Length && text[next] is not ('*' or '`' or '[')) next++;
            paragraph.Inlines.Add(new Run { Text = text[at..next] });
            at = next;
        }
    }

    private static FontFamily Mono => _mono ??= new FontFamily("Cascadia Mono, Consolas, Courier New");
    private static FontFamily? _mono;
}
