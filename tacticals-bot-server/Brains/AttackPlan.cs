using tacticals_api_server.Domain;

namespace tacticals_bot_server.Brains;

/// <summary>
/// A bot's strategy: the army it brings and how it goes about its battle with it, drawn at the start so
/// that no two are alike. The way it takes is drawn anew for every attack (RuleBrain.PickApproach).
/// </summary>
public class AttackPlan
{
    public string Name { get; private init; } = string.Empty;
    /// <summary>
    /// Fills the army grid's 30 cells: a soldier or a crate (3 grenades, or a turret) 1, a rocket crate
    /// or a heli 2, a tank or a gun 4.
    /// </summary>
    public ArmySetup Army { get; private init; } = new();
    /// <summary>
    /// At most this many stay at the base. The armies often miss each other on their ways, and then it
    /// is a race: with two guards ours fell first.
    /// </summary>
    public int Guards { get; private init; } = 4;
    /// <summary>How many walk to the villagers' camp; with FliesToCamp only if the heli can't take them.</summary>
    public int CampSquad { get; private init; }
    /// <summary>The heli first drops men at the camp, and the attack waits for them.</summary>
    public bool FliesToCamp { get; private init; }
    /// <summary>The helis carry part of the attack to the other side of the enemy base (RuleBrain.Airborne).</summary>
    public bool IsAirborne { get; private init; }
    /// <summary>All tanks go along; otherwise one stays at the base.</summary>
    public bool TanksAttack { get; private init; }
    /// <summary>The guards take the rockets, not the attackers.</summary>
    public bool RocketsAtHome { get; private init; }
    /// <summary>Always goes for the nearest base.</summary>
    public bool GoesNearest { get; private init; }
    /// <summary>Everyone waits before the base, as a group, until a first attack has been beaten off or none has come for long enough.</summary>
    public bool Holds { get; private init; }
    /// <summary>The attack goes by the villagers' camp and takes the recruits along.</summary>
    public bool ViaCamp { get; private init; }
    /// <summary>Shells on the enemy base before anyone sets foot on it.</summary>
    public int Shells { get; private init; }
    /// <summary>How far off the straight line the way may lead, as a share of its length.</summary>
    public float Detour { get; private init; } = 0.3f;

    // Whoever guards or recruits is missing from the attack, and two men take no base: only the plans
    // that go by the camp, or wait anyway, send a squad there.
    private static readonly AttackPlan[] PLANS =
    [
        new() { Name = "rush", Guards = 3, Detour = 0.15f, GoesNearest = true, TanksAttack = true,
            Army = new() { SoldierCount = 20, TankCount = 1, HeliCount = 1, RocketCrateCount = 1, GrenadeCrateCount = 2 } },
        new() { Name = "airborne", Guards = 3, IsAirborne = true, RocketsAtHome = true,
            Army = new() { SoldierCount = 17, HeliCount = 2, ArtiCount = 1, RocketCrateCount = 1, GrenadeCrateCount = 2, TurretCrateCount = 1 } },
        new() { Name = "siege", Guards = 3, Shells = 6, FliesToCamp = true,
            Army = new() { SoldierCount = 15, TankCount = 1, ArtiCount = 2, HeliCount = 1, TurretCrateCount = 1 } },
        new() { Name = "armour", TanksAttack = true,
            Army = new() { SoldierCount = 17, TankCount = 2, RocketCrateCount = 1, GrenadeCrateCount = 2, TurretCrateCount = 1 } },
        new() { Name = "ambush", CampSquad = 3, Holds = true,
            Army = new() { SoldierCount = 19, TankCount = 1, RocketCrateCount = 2, GrenadeCrateCount = 2, TurretCrateCount = 1 } },
        new() { Name = "village", CampSquad = 3, ViaCamp = true, FliesToCamp = true,
            Army = new() { SoldierCount = 19, TankCount = 1, HeliCount = 1, RocketCrateCount = 1, GrenadeCrateCount = 2, TurretCrateCount = 1 } },
    ];

    /// <summary>The one asked for, if there is one of that name; else any that suits the map.</summary>
    public static AttackPlan Pick(Random random, bool hasCamp, string? name = null)
    {
        var plans = PLANS.ToList();
        if (plans.Find(p => p.Name == name) is { } asked)
            return asked;
        plans.RemoveAll(p => p.ViaCamp && !hasCamp);
        return plans[random.Next(plans.Count)];
    }

    /// <summary>Another one than <paramref name="last"/>, of those that can still be played; the same again if there is none.</summary>
    public static AttackPlan PickNext(Random random, AttackPlan last, Predicate<AttackPlan> isPlayable)
    {
        var plans = PLANS.Where(p => p.Name != last.Name && isPlayable(p)).ToList();
        return plans.Count == 0 ? last : plans[random.Next(plans.Count)];
    }
}
