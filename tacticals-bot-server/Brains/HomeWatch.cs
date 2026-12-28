using tacticals_api_server.Domain.Bots;

namespace tacticals_bot_server.Brains;

/// <summary>
/// Keeps count of the enemies that got past our attackers. Each one seen is remembered beyond the
/// minute the team's marks last; once out of sight it is taken to be making for our base at walking
/// pace. It is only a guess, but by the time the guards see it nobody gets home any more.
/// </summary>
public class HomeWatch
{
    /// <summary>Out of the group's sight for so long, it is no longer the group's to deal with (as RuleBrain's contact).</summary>
    private const double LOST_SECONDS = 30;
    /// <summary>How much nearer to our base than our group it has to be.</summary>
    private const float PAST_BY = 50f;
    private const float WALK = 2.5f;
    /// <summary>A mark is dropped after 60 s; one gone sooner is dead.</summary>
    private const double MARK_SECONDS = 55;
    /// <summary>Not at our base so long after it should have been: it went somewhere else.</summary>
    private const double OVERDUE_SECONDS = 90;
    /// <summary>One last seen this near its own base is guarding it.</summary>
    private const float ITS_BASE = 150f;

    private readonly Dictionary<string, (BotPoint At, double SeenAt)> _seen = new();

    public void Update(BotTurnRequest turn, BotBase home, Func<BotEnemy, bool> isHarmless)
    {
        var marks = turn.Enemies.ToDictionary(e => e.Id);
        foreach (var (id, seen) in _seen.ToList())
        {
            bool dead = !marks.ContainsKey(id) && turn.Time - seen.SeenAt < MARK_SECONDS;
            if (dead || turn.Time > seen.SeenAt + seen.At.DistanceTo(home.Position) / WALK + OVERDUE_SECONDS)
                _seen.Remove(id);
        }

        foreach (var enemy in turn.Enemies)
        {
            if (isHarmless(enemy) || turn.Bases.Any(b => !b.IsMine && b.Position.DistanceTo(enemy.Position) < ITS_BASE))
                _seen.Remove(enemy.Id);
            else
                _seen[enemy.Id] = (enemy.Position, enemy.InSight ? turn.Time : turn.Time - enemy.Age);
        }
    }

    /// <summary>When each of those would be at our base who are probably nearer to it than the group, and not in a fight with it.</summary>
    public List<double> ArrivalsPast(double time, BotPoint home, BotPoint group, float contactRadius) => _seen.Values.Where(seen =>
    {
        double age = time - seen.SeenAt;
        if (age < LOST_SECONDS && seen.At.DistanceTo(group) < contactRadius)
            return false;
        return seen.At.DistanceTo(home) - WALK * age < group.DistanceTo(home) - PAST_BY;
    }).Select(seen => seen.SeenAt + seen.At.DistanceTo(home) / WALK).ToList();
}
