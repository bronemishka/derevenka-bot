using System.Text;
using System.Text.RegularExpressions;

namespace DerevenkaBot.Core.Application;

// Source links use the real host as the label. Keep these links intact across Telegram messages and fallbacks.
internal static partial class ChatCitationLinks
{
    [GeneratedRegex(@"\[(?<host>[A-Za-z0-9._:%-]+)\]\(<(?<url>https?://[^\s<>]+)>\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SourceLink();

    public static string? ForUrl(string? url)
    {
        if (!TryWebUrl(url, out var address)) return null;
        return $"[{address.IdnHost.Trim('[', ']')}](<{address.AbsoluteUri}>)";
    }

    private static bool TryWebUrl(string? url, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? address) =>
        Uri.TryCreate(url, UriKind.Absolute, out address) && address.Scheme is "http" or "https" &&
        address.Host.Length > 0 && address.UserInfo.Length == 0;

    public static IEnumerable<(string Text, string? Href)> Segments(string text)
    {
        var start = 0;
        foreach (Match match in SourceLink().Matches(text))
        {
            if (!TryWebUrl(match.Groups["url"].Value, out var url) ||
                !match.Groups["host"].Value.Equals(url.IdnHost.Trim('[', ']'), StringComparison.OrdinalIgnoreCase)) continue;
            if (start < match.Index) yield return (text[start..match.Index], null);
            yield return (match.Value, url.AbsoluteUri);
            start = match.Index + match.Length;
        }
        if (start < text.Length) yield return (text[start..], null);
    }

    public static string ToTelegramHtml(string text)
    {
        var html = new StringBuilder();
        foreach (var (segment, href) in Segments(text))
        {
            if (href == null) html.Append(Texts.Escape(segment));
            else html.Append("<a href=\"").Append(Texts.Escape(href)).Append("\">")
                .Append(Texts.Escape(new Uri(href).IdnHost.Trim('[', ']'))).Append("</a>");
        }
        return html.ToString();
    }
}
