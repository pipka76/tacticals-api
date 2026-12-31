using System.Text.Json.Serialization;

namespace tacticals_api_server.Domain.Bots;

/// <summary>
/// Contract between a battle's game server and the Bot server. The game server always calls:
/// POST bot/start once per bot (what the battlefield is like, answered with the army it brings),
/// POST bot/turn about once a second (what its team knows now, answered with orders) and
/// POST bot/end. Authenticated with "Authorization: Bearer" and the secret both are configured with.
/// Coordinates are world metres, X and Z of the game (Z is Y here).
/// </summary>
public static class BotProtocol
{
    /// <summary>Raise it with any change an older peer would misread; bot/start refuses another one.</summary>
    public const int Version = 4;

    // Environment variables the API sets on the game server process.
    public const string UrlEnv = "TACTICALS_BOT_URL";
    public const string SecretEnv = "TACTICALS_BOT_SECRET";

    public const string StartPath = "bot/start";
    public const string TurnPath = "bot/turn";
    public const string EndPath = "bot/end";
}

public readonly record struct BotPoint(float X, float Y)
{
    public float DistanceTo(BotPoint other) => MathF.Sqrt((X - other.X) * (X - other.X) + (Y - other.Y) * (Y - other.Y));
}

/// <summary>
/// The map in square cells of CellSize metres; cell (x, y) is at index y * Width + x of each array.
/// </summary>
public class BotMap
{
    public int Width { get; set; }
    public int Height { get; set; }
    public float CellSize { get; set; }
    /// <summary>Metres, rounded.</summary>
    public short[] Heights { get; set; } = [];
    /// <summary>Whether ground units can go there: '1' or '0' per cell.</summary>
    public string Passable { get; set; } = string.Empty;
    /// <summary>Whether trees grow there: '1' or '0' per cell.</summary>
    public string Forest { get; set; } = string.Empty;
}

/// <summary>
/// A bot joins a battle. Its team and the bases are only decided once everyone has deployed, so they
/// come with each turn. Sent again for the same session when the Bot server has forgotten it.
/// </summary>
public class BotStartRequest
{
    public int Version { get; set; }
    public Guid Session { get; set; }
    public string Name { get; set; } = string.Empty;
    public BotMap Map { get; set; } = new();
    /// <summary>The villagers' camp, if the map has one.</summary>
    public BotPoint? Camp { get; set; }
}

public class BotStartReply
{
    public ArmySetup Army { get; set; } = new();
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum BotUnitKind { Soldier, Tank, Heli, Artillery }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum BotUnitState
{
    Idle,
    Moving,
    Patrolling,
    Fighting,
    /// <summary>On his way into something.</summary>
    Boarding,
    /// <summary>Inside something, or at a gun: takes no orders himself.</summary>
    Inside,
    /// <summary>Anything else that is under way.</summary>
    Busy,
}

/// <summary>A living unit of the bot's own team.</summary>
public class BotUnit
{
    public string Id { get; set; } = string.Empty;
    public BotUnitKind Kind { get; set; }
    public BotPoint Position { get; set; }
    public BotUnitState State { get; set; }
    /// <summary>What he is inside of, if anything.</summary>
    public string? Carrier { get; set; }
    /// <summary>How many are aboard.</summary>
    public int Passengers { get; set; }
    /// <summary>A soldier carrying a grenade: the one thing on foot that hurts a tank.</summary>
    public bool HasGrenade { get; set; }
    /// <summary>A soldier carrying a rocket: he fires it by himself at an enemy tank or heli within 120 m that he has in view.</summary>
    public bool HasRocket { get; set; }
    /// <summary>A heli off the ground.</summary>
    public bool IsFlying { get; set; }
}

/// <summary>A crate of grenades or of rockets the team knows of, lying about for anyone to take from.</summary>
public class BotSupplyCrate
{
    public string Id { get; set; } = string.Empty;
    public BotPoint Position { get; set; }
    /// <summary>How many are left in it.</summary>
    public int Charges { get; set; }
}

/// <summary>
/// A crate with a turret in it that the team knows of. One man pulls it (a Board order at it, he
/// walks up first) and it goes up where a Build order puts it.
/// </summary>
public class BotTurretCrate
{
    public string Id { get; set; } = string.Empty;
    public BotPoint Position { get; set; }
    /// <summary>Who is pulling it, as far as the team can see.</summary>
    public string? Dragger { get; set; }
}

/// <summary>
/// A turret the team knows of, from its own plan on. A Board order gets one man onto a finished one,
/// Exit with its id among Units gets him off; he is told of as a unit with it as his Carrier.
/// </summary>
public class BotTurret
{
    public string Id { get; set; } = string.Empty;
    public BotPoint Position { get; set; }
    /// <summary>How far it is built (0-1); it can be manned at 1. At 0 the crate may still be on its way.</summary>
    public float Progress { get; set; }
    /// <summary>Someone is on it, of any team.</summary>
    public bool IsManned { get; set; }
}

/// <summary>The team's own vehicle standing empty, where the team believes it is.</summary>
public class BotVehicle
{
    public string Id { get; set; } = string.Empty;
    public BotUnitKind Kind { get; set; }
    public BotPoint Position { get; set; }
}

/// <summary>An enemy the team knows of: in sight now, or where it was last seen.</summary>
public class BotEnemy
{
    public string Id { get; set; } = string.Empty;
    public BotUnitKind Kind { get; set; }
    public BotPoint Position { get; set; }
    public bool InSight { get; set; }
    /// <summary>Seconds since it went out of sight (or has been in it).</summary>
    public float Age { get; set; }
    /// <summary>A heli in the air when last seen: no shell reaches it there.</summary>
    public bool IsFlying { get; set; }
    /// <summary>
    /// A soldier at a turret's gun, seen or only heard firing: there is a turret at Position, though
    /// Turrets has it only once someone has seen it.
    /// </summary>
    public bool IsGunner { get; set; }
    /// <summary>A soldier seen carrying a rocket, or who has just fired one (seen or heard).</summary>
    public bool HasRocket { get; set; }
}

/// <summary>A villager in sight who hasn't joined anyone.</summary>
public class BotVillager
{
    public string Id { get; set; } = string.Empty;
    public BotPoint Position { get; set; }
}

public class BotBase
{
    public BotPoint Position { get; set; }
    public bool IsMine { get; set; }
    /// <summary>Taken for good, as far as the team knows.</summary>
    public bool HasFallen { get; set; }
    /// <summary>How far its capture has got (0-1), if the team knows of one.</summary>
    public float CaptureProgress { get; set; }
}

public class BotTurnRequest
{
    public Guid Session { get; set; }
    /// <summary>Seconds since the battle began.</summary>
    public double Time { get; set; }
    public List<BotUnit> Units { get; set; } = [];
    public List<BotVehicle> Vehicles { get; set; } = [];
    public List<BotEnemy> Enemies { get; set; } = [];
    public List<BotVillager> Villagers { get; set; } = [];
    public List<BotSupplyCrate> GrenadeCrates { get; set; } = [];
    public List<BotSupplyCrate> RocketCrates { get; set; } = [];
    public List<BotTurretCrate> TurretCrates { get; set; } = [];
    public List<BotTurret> Turrets { get; set; } = [];
    public List<BotBase> Bases { get; set; } = [];
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum BotOrderKind
{
    /// <summary>Units go through all of Points and form up around the last.</summary>
    Move,
    /// <summary>Units go round Points until told otherwise.</summary>
    Patrol,
    /// <summary>Units get into Target.</summary>
    Board,
    /// <summary>Everyone inside Units gets out towards the first of Points.</summary>
    Exit,
    /// <summary>The guns among Units, or with no Units every gun of the team, shell the first of Points, if they are manned and in range.</summary>
    Fire,
    /// <summary>Soldiers stop and watch towards the first of Points through binoculars, holding fire.</summary>
    Spot,
    /// <summary>Soldiers each take a grenade, or a rocket, from the crate Target, unless they have one. Points is ignored.</summary>
    Arm,
    /// <summary>
    /// Soldiers put up what is in the crate Target at the first of Points (or right by it, where there
    /// is room), facing the second. One of them has to be pulling it, or be within a few metres. With a
    /// turret not finished as Target they work on that; Points is ignored.
    /// </summary>
    Build,
    /// <summary>
    /// Helis fly straight to the first of Points, drop everyone but the pilot there by parachute and
    /// hover on; tanks drive there and let out whoever isn't crew.
    /// </summary>
    Deploy,
    /// <summary>Helis fly straight to the first of Points and land there; nobody gets out.</summary>
    Land,
}

public class BotOrder
{
    public BotOrderKind Kind { get; set; }
    public List<string> Units { get; set; } = [];
    public string? Target { get; set; }
    public List<BotPoint> Points { get; set; } = [];
}

public class BotTurnReply
{
    public List<BotOrder> Orders { get; set; } = [];
}

public class BotEndRequest
{
    public Guid Session { get; set; }
}
