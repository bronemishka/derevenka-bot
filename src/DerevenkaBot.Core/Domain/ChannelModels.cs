namespace DerevenkaBot.Core.Domain;

public enum DiscussionAccess { Unknown, Ready, NoDiscussion, NotMember, PrivacyMode, CannotSend, NotChannel }

public sealed class ChannelDirectory
{
    public long SelectedId { get; set; }
    public long Revision { get; set; }
    public string Lore { get; set; } = "";
    public List<ChannelProfile> Channels { get; init; } = [];

    [System.Text.Json.Serialization.JsonIgnore]
    public ChannelProfile Selected => Find(SelectedId) ?? new();
    public ChannelProfile? Find(long id) => Channels.Find(p => p.ChannelId == id);
}

public sealed record ChannelProfile
{
    public long ChannelId { get; init; }
    public string Title { get; init; } = "";
    public long? EnabledFrom { get; init; }
    public string About { get; init; } = "";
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
