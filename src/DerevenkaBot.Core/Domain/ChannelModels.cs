namespace DerevenkaBot.Core.Domain;

public enum DiscussionAccess { Unknown, Ready, NoDiscussion, NotMember, PrivacyMode, CannotSend, NotChannel }

public sealed record ChannelProfile
{
    public long ChannelId { get; init; }
    public string Title { get; init; } = "";
    public long? EnabledFrom { get; init; }
    public string Lore { get; init; } = "";
    public List<ChannelMemory> Recent { get; init; } = [];
    public string LastResult { get; init; } = "";
    public long Revision { get; init; }
}

public sealed record ChannelMemory(string Post, string Comment);
public sealed record ChannelReaction(string Comment, string Summary, string Memory);
public sealed record ChannelPart(int MessageId, string Text, InputFile? Image);
public sealed record ChannelPost(long ChannelId, long ChatId, bool Preview, SortedDictionary<int, ChannelPart> Parts)
{
    internal int ReplyId => Parts.First().Key;
    internal string Caption => string.Join("\n", Parts.Values.Select(p => p.Text).Where(s => s.Length > 0).Distinct());
}
