using System.Security.Cryptography;

namespace DerevenkaBot.Core.Domain;

public enum SantaStage { Open, Drawn, Closed }
public enum SantaMailKind { Draw, Reminder, FromSanta, FromRecipient }
public sealed record SantaPair(long First, long Second);
public sealed record SantaMember(long Id, string Name, string? Username)
{
    public string Wish { get; set; } = "";
    public long? RecipientId { get; set; }
    public static SantaMember From(TelegramUserProfile profile)
    {
        var name = string.Join(" ", profile.DisplayName.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (name.Length > 60) name = name[..(char.IsHighSurrogate(name[58]) ? 58 : 59)] + "…";
        return new(profile.UserId, name.Length == 0 ? "Участник " + profile.UserId : name, profile.Username);
    }
}

public sealed class SantaGame
{
    public required string Code { get; init; }
    public required long OwnerId { get; init; }
    public required string Name { get; set; }
    public string Budget { get; set; } = "";
    public string ExchangeDate { get; set; } = "";
    public string Rules { get; set; } = "";
    public SantaStage Stage { get; set; }
    public int Revision { get; set; }
    public DateTimeOffset? LastReminder { get; set; }
    public List<SantaMember> Players { get; init; } = [];
    public List<SantaPair> Exclusions { get; init; } = [];
    public HashSet<long> Removed { get; init; } = [];

    public SantaMember? Player(long id) => Players.Find(x => x.Id == id);
    public bool CanView(long id) => OwnerId == id || Player(id) != null;
    public SantaMember? Recipient(long id) => Player(id)?.RecipientId is { } target ? Player(target) : null;
    public bool Excluded(long first, long second) => Exclusions.Any(p =>
        p.First == first && p.Second == second || p.First == second && p.Second == first);

    internal bool TryDraw()
    {
        if (Players.Count < 3 || Stage != SantaStage.Open) return false;
        var order = Players.Select(p => p.Id).ToArray();
        RandomNumberGenerator.Shuffle(order.AsSpan());
        var assignments = new Dictionary<long, long>();
        if (Exclusions.Count == 0)
        {
            for (var i = 0; i < order.Length; i++)
                assignments.Add(order[i], order[(i + 1) % order.Length]);
        }
        else
        {
            // An augmenting path can move an earlier giver when the last one has no free choice.
            var blocked = Exclusions.SelectMany(p => new[] { (p.First, p.Second), (p.Second, p.First) }).ToHashSet();
            var choices = order.ToDictionary(giver => giver,
                giver => order.Where(id => id != giver && !blocked.Contains((giver, id))).ToArray());
            foreach (var list in choices.Values) RandomNumberGenerator.Shuffle(list.AsSpan());
            var giverFor = new Dictionary<long, long>();
            bool Match(long giver, HashSet<long> visited)
            {
                foreach (var id in choices[giver])
                {
                    if (!visited.Add(id)) continue;
                    if (giverFor.TryGetValue(id, out var previous) && !Match(previous, visited)) continue;
                    giverFor[id] = giver;
                    return true;
                }
                return false;
            }
            foreach (var giver in order)
                if (!Match(giver, [])) return false;
            foreach (var (recipient, giver) in giverFor) assignments.Add(giver, recipient);
        }
        foreach (var player in Players) player.RecipientId = assignments[player.Id];
        Stage = SantaStage.Drawn;
        return true;
    }
}
