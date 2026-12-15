namespace DerevenkaBot.Core.Domain;

public sealed record BotButton(string Text, string? Action = null, string? Url = null, string? Copy = null);

public sealed class BotCard(string text)
{
    public string Text { get; } = text;
    public List<BotButton[]> Rows { get; } = [];

    public BotCard Row(params BotButton[] buttons)
    {
        Rows.Add(buttons);
        return this;
    }
}
