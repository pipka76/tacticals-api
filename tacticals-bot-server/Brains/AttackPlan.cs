namespace tacticals_bot_server.Brains;

/// <summary>
/// How a bot goes about its battle, drawn at the start so that no two are alike. The way it takes is
/// drawn anew for every attack (RuleBrain.PickApproach).
/// </summary>
public class AttackPlan
{
    public string Name { get; private init; } = string.Empty;
    /// <summary>
    /// At most this many stay at the base. The armies often miss each other on their ways, and then it
    /// is a race: with two guards ours fell first.
    /// </summary>
    public int Guards { get; private init; } = 4;
    public int CampSquad { get; private init; }
    /// <summary>Everyone waits at home so long, or until a first attack has been beaten off.</summary>
    public double HoldSeconds { get; private init; }
    /// <summary>The attack goes by the villagers' camp and takes the recruits along.</summary>
    public bool ViaCamp { get; private init; }
    /// <summary>Shells on the enemy base before anyone sets foot on it.</summary>
    public int Shells { get; private init; }
    /// <summary>How far off the straight line the way may lead, as a share of its length.</summary>
    public float Detour { get; private init; } = 0.3f;

    // Whoever guards or recruits is missing from the attack, and two men take no base: only the plan
    // that goes by the camp, or waits anyway, sends a squad there.
    public static AttackPlan Pick(Random random) => random.Next(6) switch
    {
        0 => new AttackPlan { Name = "rush", Guards = 3, Detour = 0.15f },
        1 => new AttackPlan { Name = "flank" },
        2 => new AttackPlan { Name = "siege", Shells = 6 },
        3 => new AttackPlan { Name = "counter", CampSquad = 3, HoldSeconds = 120 + 120 * random.NextDouble() },
        _ => new AttackPlan { Name = "by the camp", CampSquad = 3, ViaCamp = true },
    };
}
