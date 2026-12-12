using Markdig;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Renderers;
using Markdig.Renderers.Html.Inlines;
using Markdig.Syntax.Inlines;

namespace DerevenkaBot.Core.Telegram;

internal static class ChatMarkdown
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml()
        .UseSoftlineBreakAsHardlineBreak()
        .UsePipeTables()
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
        .Build();

    public static string ToRichHtml(string markdown)
    {
        using var writer = new StringWriter();
        var renderer = new HtmlRenderer(writer);
        Pipeline.Setup(renderer);
        renderer.ObjectRenderers.Replace<LinkInlineRenderer>(new ChatLinkRenderer());
        renderer.ObjectRenderers.Replace<AutolinkInlineRenderer>(new ChatAutolinkRenderer());
        renderer.Render(Markdown.Parse(markdown, Pipeline));
        // Telegram's rich HTML uses table rows directly and represents line breaks with <br>.
        return writer.ToString().TrimEnd()
            .Replace("<thead>", "").Replace("</thead>", "")
            .Replace("<tbody>", "").Replace("</tbody>", "")
            .Replace("<br />" + writer.NewLine, "<br>");
    }

    private static bool IsSupportedLink(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var target) &&
        target.Scheme is "https" or "http" or "mailto" or "tel";

    private sealed class ChatLinkRenderer : LinkInlineRenderer
    {
        protected override void Write(HtmlRenderer renderer, LinkInline link)
        {
            var url = link.GetDynamicUrl?.Invoke() ?? link.Url;
            if (link.IsImage || !IsSupportedLink(url))
            {
                renderer.WriteChildren(link);
                return;
            }

            base.Write(renderer, link);
        }
    }

    private sealed class ChatAutolinkRenderer : AutolinkInlineRenderer
    {
        protected override void Write(HtmlRenderer renderer, AutolinkInline link)
        {
            if (link.IsEmail || IsSupportedLink(link.Url))
                base.Write(renderer, link);
            else
                renderer.WriteEscape(link.Url);
        }
    }
}
