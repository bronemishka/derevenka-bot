using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DerevenkaBot.Core.Application;

namespace DerevenkaBot.Core.Infrastructure;

internal static partial class OpenAiWebCitations
{
    [GeneratedRegex(@"\uE200cite[^\uE201\r\n]*\uE201")]
    private static partial Regex CitationMarker();

    [GeneratedRegex(@"^\(?\[(?<label>[^\[\]\r\n]+)\]\(<?(?<url>https?://[^\s<>]+?)>?\)\)?$", RegexOptions.IgnoreCase)]
    private static partial Regex MarkdownCitation();

    public static string Format(string text, IEnumerable<JsonElement> annotations)
    {
        var placements = new List<(int Start, int End, string Label, string Link)>();
        List<int>? offsets = null;
        foreach (var annotation in annotations)
        {
            if (annotation.ValueKind != JsonValueKind.Object || !annotation.TryGetProperty("type", out var type) ||
                type.GetString() != "url_citation" || !annotation.TryGetProperty("url", out var url) ||
                url.ValueKind != JsonValueKind.String || ChatCitationLinks.ForUrl(url.GetString()) is not { } link) continue;

            var start = text.Length;
            var end = text.Length;
            if (Index(annotation, "start_index") is { } from && Index(annotation, "end_index") is { } to && to >= from)
            {
                offsets ??= CharacterOffsets(text);
                if (to < offsets.Count) { start = offsets[from]; end = offsets[to]; }
                // Some compatible transports count UTF-16 units. Prefer an identifiable citation token in that case.
                if (to <= text.Length && (from == 0 || from == text.Length || !char.IsLowSurrogate(text[from])) &&
                    (to == text.Length || !char.IsLowSurrogate(text[to])) && IsCitationToken(text[from..to]))
                { start = from; end = to; }
            }
            var span = text[start..end].Trim();
            var markdown = MarkdownCitation().Match(span);
            var label = "";
            if (markdown.Success && ChatCitationLinks.ForUrl(markdown.Groups["url"].Value) == link)
            {
                var existing = markdown.Groups["label"].Value;
                if (!link.StartsWith("[" + existing + "]", StringComparison.OrdinalIgnoreCase)) label = existing;
            }
            else if (!IsMarker(span)) start = end; // The annotation can cover a factual sentence. Keep its words.
            placements.Add((start, end, label, link));
        }
        if (placements.Count == 0) return CitationMarker().Replace(text, "");

        var result = new StringBuilder();
        var cursor = 0;
        foreach (var group in placements.OrderBy(p => p.Start).ThenBy(p => p.End).GroupBy(p => (p.Start, p.End)))
        {
            if (group.Key.Start > cursor) result.Append(text, cursor, group.Key.Start - cursor);
            var label = group.First().Label;
            if (label.Length > 0) result.Append(label);
            if (result.Length > 0 && !char.IsWhiteSpace(result[^1])) result.Append(' ');
            result.AppendJoin(" ", group.Select(p => p.Link).Distinct(StringComparer.Ordinal));
            cursor = Math.Max(cursor, group.Key.End);
            if (cursor < text.Length && char.IsLetterOrDigit(text[cursor])) result.Append(' ');
        }
        result.Append(text.AsSpan(cursor));
        return CitationMarker().Replace(result.ToString(), "");
    }

    private static int? Index(JsonElement annotation, string key) =>
        annotation.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var index) && index >= 0 ? index : null;

    private static bool IsMarker(string text) => text.Length > 0 && CitationMarker().Match(text) is { Success: true } match &&
        match.Index == 0 && match.Length == text.Length;
    private static bool IsCitationToken(string text) => IsMarker(text.Trim()) || MarkdownCitation().IsMatch(text.Trim());
    private static List<int> CharacterOffsets(string text)
    {
        var offsets = new List<int>(text.Length + 1) { 0 };
        foreach (var rune in text.EnumerateRunes()) offsets.Add(offsets[^1] + rune.Utf16SequenceLength);
        return offsets;
    }
}
