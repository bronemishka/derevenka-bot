using DerevenkaBot.Core.Domain;
using DerevenkaBot.Core.Infrastructure;

namespace DerevenkaBot.Core.Application;

public sealed class ImageConversationService(ImageDatabase db)
{
    public PromptReply? FindReply(long chatId, int messageId) => db.Run(s =>
        s.Prompts.Find(x => x.Owner.ChatId == chatId && x.MessageId == messageId));
    public PromptReply? FindActive(Actor actor) => db.Run(s =>
        s.Prompts.LastOrDefault(x => x.Owner == actor && x.ExpiresAt > DateTimeOffset.UtcNow));
    public void Start(PromptReply prompt) => db.Run(s =>
    {
        if (s.Prompts.Any(x => x.Id == prompt.Id)) return false;
        var now = DateTimeOffset.UtcNow;
        if (s.Prompts.Any(x => x.Owner == prompt.Owner && x.MessageId > prompt.MessageId && x.ExpiresAt > now))
            prompt = prompt with { ExpiresAt = now };
        else CloseActive(s, prompt.Owner);
        s.Prompts.Add(prompt);
        return true;
    });
    public void Complete(PromptReply? prompt)
    {
        if (prompt != null) db.Run(s => { Expire(s, x => x.Id == prompt.Id); return true; });
    }
    public void Cancel(Actor actor) => Cancel(actor, null);
    public (PromptReply? Prompt, bool Cancelled) Cancel(Actor actor, int? promptMessageId) => db.Run(s =>
    {
        var now = DateTimeOffset.UtcNow;
        var prompt = promptMessageId is { } id
            ? s.Prompts.Find(x => x.Owner == actor && x.MessageId == id)
            : s.Prompts.LastOrDefault(x => x.Owner == actor && x.ExpiresAt > now);
        if (promptMessageId.HasValue && (prompt == null || prompt.ExpiresAt <= now))
            return (prompt, false);

        Expire(s, x => x.Owner == actor);
        var index = s.Drafts.FindIndex(x => x.Id == DatabaseState.ActorKey(actor));
        if (index >= 0) s.Drafts[index] = s.Drafts[index] with { ExpiresAt = now };
        return (prompt, true);
    });
    public void ClearPrompts(Actor actor) => db.Run(s => { CloseActive(s, actor); return true; });
    internal static void CloseActive(DatabaseState state, Actor actor) => Expire(state, x => x.Owner == actor);
    private static void Expire(DatabaseState state, Func<PromptReply, bool> predicate)
    {
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < state.Prompts.Count; i++)
            if (state.Prompts[i].ExpiresAt > now && predicate(state.Prompts[i]))
                state.Prompts[i] = state.Prompts[i] with { ExpiresAt = now };
    }
}
