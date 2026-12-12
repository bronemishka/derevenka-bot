namespace DerevenkaBot.Core.Application;

internal static class ImageModeration
{
    public const string Blocked = "moderation_blocked";
    public const string InputBlocked = "moderation_blocked_input";
    public const string OutputBlocked = "moderation_blocked_output";

    public static bool IsBlocked(string? code) => code is Blocked or InputBlocked or OutputBlocked;
}
