namespace DerevenkaBot.Core.Domain;

public sealed record TelegramUserProfile(long UserId, string DisplayName, string? Username)
{
    public bool HasDetails => DisplayName.Length > 0 || Username != null;

    public static TelegramUserProfile FromNames(long id, string? first, string? last, string? username)
    {
        var name = string.Join(" ", new[] { first?.Trim(), last?.Trim() }.Where(s => !string.IsNullOrEmpty(s)));
        var handle = username?.Trim().TrimStart('@');
        return new(id, name, string.IsNullOrEmpty(handle) ? null : handle);
    }
}
