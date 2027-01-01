using tacticals_api_server.Domain.Bots;

namespace tacticals_bot_server.Brains;

/// <summary>
/// Keeps count of the enemies that got past our attackers. Each one seen on his way to our base, or near it
/// already, is remembered beyond the minute the team's marks last; once out of sight he is taken to go on
/// there at walking pace. It is only a guess, but by the time the guards see him nobody gets home any more.
/// Only who can take a base counts, and only who was coming: with everyone who went out of sight taken
/// for one, half of the attack turned back after every skirmish.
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

    /// <summary>He is coming once he has got so much nearer to our base within so long, until he goes as much the other way: he may stop to fight.</summary>
    private const float COMING_BY = 8f;
    private const double COMING_SECONDS = 6;
    /// <summary>Or if he is this near it, whichever way he goes.</summary>
    private const float AT_OUR_DOOR = 250f;

    private readonly Dictionary<string, (BotPoint At, double SeenAt)> _seen = new();
    /// <summary>How far from our base each one in sight has been over the last COMING_SECONDS, oldest first.</summary>
    private readonly Dictionary<string, List<(float Distance, double Time)>> _ways = new();

    private readonly HashSet<string> _coming = new();

    private bool IsComing(BotTurnRequest turn, BotBase home, BotEnemy enemy)
    {
        float distance = enemy.Position.DistanceTo(home.Position);
        if (!_ways.TryGetValue(enemy.Id, out var way))
            _ways[enemy.Id] = way = [];
        // Lost, he is still taken for what he was when last seen.
        if (enemy.InSight)
        {
            way.RemoveAll(w => turn.Time - w.Time > COMING_SECONDS);
            way.Add((distance, turn.Time));
            float nearer = way[0].Distance - distance;
            if (nearer > COMING_BY)
                _coming.Add(enemy.Id);
            else if (nearer < -COMING_BY)
                _coming.Remove(enemy.Id);
        }
        return distance < AT_OUR_DOOR || _coming.Contains(enemy.Id);
    }

    public void Update(BotTurnRequest turn, BotBase home, Func<BotEnemy, bool> isHarmless)
    {
        var marks = turn.Enemies.ToDictionary(e => e.Id);
        foreach (var (id, seen) in _seen.ToList())
        {
            bool dead = !marks.ContainsKey(id) && turn.Time - seen.SeenAt < MARK_SECONDS;
            if (dead || turn.Time > seen.SeenAt + seen.At.DistanceTo(home.Position) / WALK + OVERDUE_SECONDS)
                _seen.Remove(id);
        }

        foreach (var id in _ways.Keys.Where(id => !marks.ContainsKey(id)).ToList())
        {
            _ways.Remove(id);
            _coming.Remove(id);
        }

        foreach (var enemy in turn.Enemies)
        {
            if (enemy.IsFlying || enemy.IsGunner || enemy.Kind is BotUnitKind.Heli or BotUnitKind.Artillery || !IsComing(turn, home, enemy)
                || isHarmless(enemy) || turn.Bases.Any(b => !b.IsMine && b.Position.DistanceTo(enemy.Position) < ITS_BASE))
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
