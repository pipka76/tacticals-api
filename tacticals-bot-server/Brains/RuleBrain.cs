using tacticals_api_server.Domain.Bots;

namespace tacticals_bot_server.Brains;

/// <summary>
/// Plays by fixed rules. Soldiers crew the tanks and guns; a squad recruits the villagers, a few
/// guard the base, everyone else goes for the nearest enemy base and stands on it until it falls.
/// The guards keep watch around the base with a tank, never long in one place, and go to the flag
/// when it is in danger (Defend). When enemies get past the attackers (HomeWatch), part of those turn
/// back at once, a tank first; when the base is attacked, everyone near enough does.
///
/// The attackers go as one group (LeadGroup): in a spread line, a bound at a time, the tanks level
/// with them and the guns behind. Meeting enemies, the group stands and fights, closes in when it is
/// clearly stronger and falls back towards the guns when clearly weaker, by what the team knows.
///
/// A rifle does nothing to a tank. So before setting out they take grenades from the crates they
/// brought (ArmSoldiers), and numbers alone never decide about a tank (PickTankStance): those with
/// grenades close in on it, the others stay back, and with nothing to stop it they get out of its reach.
///
/// An army with a turret crate has two guards put the gun up near the flag, and one of them man it (RaiseTurret).
/// Attackers who know of an enemy's stay out of its reach while their guns shell it and their tanks
/// go for its gunner, and storm it when that takes too long or there are none (KeepsOff).
///
/// Most armies bring a heli: it drops men at the camp and scouts (RuleBrain.Heli.cs), or two carry half
/// of the attack to the other side of the enemy base (RuleBrain.Airborne.cs).
///
/// A rocket is as good against a tank as one of our own: who has it stands in the second rank, and for a
/// moment the group just holds to let him fire (PickTankStance).
///
/// The army and how it goes about it are drawn at the start (AttackPlan); after a beaten attack it goes on by
/// another strategy, and late in the battle nobody waits any more (RuleBrain.Plans.cs). And the way and the base it goes for with
/// every attack (PickApproach). The guns stay far behind, shell the base they are about to attack,
/// and go home when the attack is dead (MoveGun); one short of men is filled up, taken over from the
/// enemy, or left (CrewVehicles, LeaveGuns).
///
/// Nobody fires on a Move order, so everything that may meet an enemy is a Patrol: soldiers and
/// tanks stop for whoever they meet and go on after. One with a single point ends standing there.
/// </summary>
public partial class RuleBrain(string? strategy = null) : IBotBrain
{
    public string Strategy => _plan.Name;

    private const int CREW = 3;
    /// <summary>Of those on foot at the start, at most this share stays as guards.</summary>
    private const float GUARD_SHARE = 0.4f;
    /// <summary>A vehicle is only crewed while this many stay on foot: only they can take a base.</summary>
    private const int MIN_ON_FOOT = 4;
    private const float CREW_REACH = 150f;
    /// <summary>A gun is worth more than another two rifles.</summary>
    private const int GUN_MIN_ON_FOOT = 2;
    /// <summary>To one of our own guns they come from this far.</summary>
    private const float GUN_CREW_REACH = 300f;
    /// <summary>Without a full crew a gun does nothing: with nobody coming, whoever is left goes after so long.</summary>
    private const double SHORT_GUN_SECONDS = 15;
    /// <summary>The crew can't defend itself at the gun: with an enemy soldier this near it gets off and fights...</summary>
    private const float GUN_OVERRUN = 45f;
    /// <summary>...and nobody gets on with one within this.</summary>
    private const float GUN_CLEAR = 60f;
    /// <summary>An enemy's gun seen from within this with none of its crew about, for so long, is there to be taken.</summary>
    private const float GUN_LOOK = 45f;
    private const double GUN_LOOK_SECONDS = 3;
    /// <summary>From here they get on; up to here they come ready to fight.</summary>
    private const float GUN_TAKE_REACH = 10f;
    /// <summary>Not ours by then: somebody is on it after all.</summary>
    private const double GUN_TAKE_SECONDS = 150;
    /// <summary>The crew stands within this of its gun.</summary>
    private const float CREW_SPOTS = 6f;

    /// <summary>Within this of a base's flag they are there (the capture zone is 25 m).</summary>
    private const float AT_BASE = 20f;
    private const float RING = 14f;
    private const float ALARM_RADIUS = 120f;
    private const float RECALL_RADIUS = 350f;
    /// <summary>A tank is twice as fast.</summary>
    private const float TANK_RECALL_RADIUS = 700f;
    /// <summary>
    /// The posts of those who hold the flag while it is in danger: inside the capture zone (25 m), since one
    /// living man in it holds the base, and too far apart for one blast to take two.
    /// </summary>
    private const float POST_RADIUS = 22f;
    private const float INNER_POST_RADIUS = 9f;
    /// <summary>Degrees off the way the enemy comes, in the order the posts are filled.</summary>
    private static readonly float[] POST_ANGLES = [0f, 50f, -50f, 100f, -100f];
    /// <summary>
    /// A guard on his post looks the way he came to it, a quarter turn to either side. So he comes
    /// to it from this far behind, or the enemy walks up to his back.
    /// </summary>
    private const float POST_RUN_UP = 6f;
    /// <summary>
    /// Otherwise the defenders are out here: past what is shelled around a flag, and near enough to be back
    /// in the zone before three men can take it (20 s).
    /// </summary>
    private const float OUTPOST_MIN = 38f;
    private const float OUTPOST_MAX = 52f;
    /// <summary>Nor does the way from one to the next come nearer the flag than this.</summary>
    private const float OUTPOST_WAY = 31f;
    /// <summary>Degrees to either side of the front.</summary>
    private const float OUTPOST_ARC = 110f;
    /// <summary>As much room between two of them as anyone needs.</summary>
    private const float OUTPOST_ROOM = 30f;
    private const int OUTPOST_TRIES = 24;
    /// <summary>He stays at least so long at one, at most twice that.</summary>
    private const double OUTPOST_SECONDS = 60;
    private const float OUTPOST_LOSS_RADIUS = 30f;
    /// <summary>An enemy this near the flag, or a capture, brings so many men into the zone, until it has been quiet for so long.</summary>
    private const float FLAG_ALARM = 38f;
    private const int FLAG_HOLDERS = 4;
    private const double FLAG_ALARM_SECONDS = 15;
    /// <summary>From here on they no longer fight their way there.</summary>
    private const float FLAG_URGENT = 0.1f;
    /// <summary>Later home than this after the enemy is as good as not at all: by then the base has fallen.</summary>
    private const double TOO_LATE_SECONDS = 60;
    /// <summary>About what it takes to walk here from where the armies meet.</summary>
    private const double QUIET_SECONDS = 300;
    private const float WALK_SPEED = 2.5f;
    private const float TANK_SPEED = 5f;
    /// <summary>On a base for so long and nothing happens: its team is out already.</summary>
    private const double DEAD_BASE_SECONDS = 60;
    private const double CAMP_WAIT_SECONDS = 20;

    /// <summary>Attackers this near each other are one group; the rest catch up with it.</summary>
    private const float GROUP_RADIUS = 80f;
    /// <summary>Those behind are only waited for from within this, and so long in all.</summary>
    private const float GATHER_RADIUS = 250f;
    private const double GATHER_SECONDS = 25;
    /// <summary>This near an enemy base with nobody in the way the line breaks up and everyone gets onto it: whoever is first wins.</summary>
    private const float ASSAULT = 100f;
    /// <summary>And this near whoever is in the way.</summary>
    private const float ON_BASE = 40f;
    private const float BOUND = 100f;
    private const double BOUND_SECONDS = 70;
    private const float PRESS_BOUND = 20f;
    private const float FALL_BACK_BOUND = 60f;

    /// <summary>Enemies known within this of the group are the ones it has to deal with.</summary>
    private const float CONTACT_RADIUS = 120f;
    /// <summary>
    /// So long after they went out of sight they still are: let past, they are at our base before we
    /// are at theirs.
    /// </summary>
    private const float CONTACT_SECONDS = 30f;
    /// <summary>A vehicle near for so long without a fight, standing still, is an empty one.</summary>
    private const double HARMLESS_SECONDS = 25;
    /// <summary>What a tank counts for next to a soldier.</summary>
    private const float TANK_WORTH = 4f;
    private const float PRESS_ODDS = 1.5f;
    private const float FALL_BACK_ODDS = 0.6f;
    private const double STANCE_SECONDS = 8;
    /// <summary>Falling back turns their backs to the enemy: not over and over.</summary>
    private const double FALL_BACK_PAUSE = 60;

    /// <summary>A tank fires to 70 m; this far from it they are out of its reach even if it comes on a little.</summary>
    private const float TANK_REACH = 85f;
    private const float TANK_FIRE = 70f;
    /// <summary>With a tank against them a group stands so long for its rocket to be fired.</summary>
    private const double ROCKET_WAIT_SECONDS = 15;
    /// <summary>One may miss, or go at a soldier who is nearer.</summary>
    private const float GRENADES_PER_TANK = 2f;
    /// <summary>Getting away from a tank they can't hurt: longer than from men, whose bullets hit a back as well.</summary>
    private const double TANK_FALL_BACK_SECONDS = 25;
    /// <summary>From here our own tank has an enemy one well within range.</summary>
    private const float TANK_DUEL = 55f;
    /// <summary>One of ours dying this near a vehicle that "does nothing": it does.</summary>
    private const float LOSS_RADIUS = 85f;
    /// <summary>That it does nothing counts for so much less while nobody is near enough for it to fire at.</summary>
    private const double UNTESTED = 1 / 3.0;
    /// <summary>They throw from 35 m; who is sent to here has it within reach before he gets there.</summary>
    private const float THROW_FROM = 25f;
    /// <summary>Only from a crate this near.</summary>
    private const float ARM_REACH = 60f;
    /// <summary>
    /// The turret stands so far from the flag, out of the capture zone like the outposts but with all of
    /// it in reach, and up to so many degrees off the front.
    /// </summary>
    private const float TURRET_MIN = 32f;
    private const float TURRET_MAX = 42f;
    private const float TURRET_ARC = 60f;
    /// <summary>One within this of the flag is the base's.</summary>
    private const float TURRET_AT_HOME = 55f;
    private const int TURRET_BUILDERS = 2;
    /// <summary>Not up after so long of trying: it isn't going to be.</summary>
    private const double TURRET_SECONDS = 150;
    /// <summary>A gunner stands this near the middle of his turret.</summary>
    private const float GUNNER_SPOT = 3f;
    /// <summary>A turret fires at 80 m; the men wait for it to fall this far from it.</summary>
    private const float NEST_REACH = 95f;
    /// <summary>One known this near the group, or the base it goes for, is in its way.</summary>
    private const float NEST_NEAR = 130f;
    /// <summary>A rifle reaches 50 m, and the gunner stands in the open: this near they shoot him rather than turn their backs.</summary>
    private const float NEST_FIGHT = 55f;
    /// <summary>What it counts for next to a soldier, on top of its gunner.</summary>
    private const float NEST_WORTH = 4f;
    /// <summary>So long in all an attack waits for turrets to fall. After that everyone goes at once.</summary>
    private const double NEST_SECONDS = 120;
    /// <summary>The attack waits so long, from the first turn on, for those getting grenades.</summary>
    private const double ARM_SECONDS = 45;

    /// <summary>
    /// How far in front of the men the tanks go: a tank fires at 70 m, a soldier sees to 50, so from
    /// behind the men it would never get to shoot. And what hits a tank kills whoever is within 7 m.
    /// </summary>
    private const float TANK_LEAD = 20f;
    private const float TANK_SPACING = 40f;
    private const float TANK_SLACK = 12f;
    private const double TANK_REPEAT = 6;
    /// <summary>It reaches 400 m: from here that is still well past whoever the group can meet.</summary>
    private const float GUN_BEHIND = 240f;
    /// <summary>To shell the base the group is about to attack it comes this near.</summary>
    private const float GUN_TO_BASE = 340f;
    /// <summary>At home it stands so far behind the flag: what comes at the guards is beyond its least range.</summary>
    private const float GUN_BEHIND_FLAG = 60f;
    private const float GUN_SLACK = 40f;
    private const float GUN_MIN_RANGE = 30f;
    private const float GUN_MAX_RANGE = 390f;
    /// <summary>No shell lands closer than this to anyone of ours: 10 m of blast and up to 12 m of scatter.</summary>
    private const float SHELL_SAFETY = 30f;
    private const double GUN_RELOAD_SECONDS = 16;
    private const float FRESH_SECONDS = 8f;
    /// <summary>With nobody in sight the guns still shell where one was seen last; a gun hardly ever moves on.</summary>
    private const float GUESS_SECONDS = 25f;
    private const float GUESS_GUN_SECONDS = 60f;
    /// <summary>The shells on a base fall this far around its flag, with none of ours within so much of it.</summary>
    private const float SHELLED_RADIUS = 25f;
    private const float SHELLED_SAFETY = SHELLED_RADIUS + SHELL_SAFETY + 10f;
    /// <summary>The group waits this far from a base being shelled, and no longer than this.</summary>
    private const float SIEGE_DISTANCE = 160f;
    private const double SIEGE_SECONDS = 180;
    /// <summary>How long the attack waits at the camp for the villagers to join.</summary>
    private const double CAMP_GATHER_SECONDS = 60;
    /// <summary>A point of the way is passed this near it.</summary>
    private const float VIA_RADIUS = 60f;
    private const double ATTACK_OVER_SECONDS = 30;
    private const float COAST_CHANCE = 0.15f;
    /// <summary>With two bases to choose from, how often it is the nearer one.</summary>
    private const float NEAREST_CHANCE = 0.6f;

    private const double REPEAT_SECONDS = 8;
    private const double STUCK_SECONDS = 25;
    private const float STUCK_DISTANCE = 4f;

    /// <summary>What a unit was last told, so it isn't told again every turn.</summary>
    private class Memory
    {
        public bool IsSoldier;
        public string Goal = string.Empty;
        public double ToldAt;
        /// <summary>Where it was when it last got anywhere, and when.</summary>
        public BotPoint At;
        public double AtSince;
    }

    private readonly Random _random = new();
    private readonly Dictionary<string, Memory> _memory = new();
    /// <summary>Soldiers on their way to crew a vehicle.</summary>
    private readonly Dictionary<string, string> _crews = new();
    /// <summary>Soldiers on their way to a grenade or rocket crate.</summary>
    private readonly Dictionary<string, string> _arming = new();
    /// <summary>Guards busy with the turret: pulling its crate, building it, or on their way to man it.</summary>
    private readonly HashSet<string> _turretMen = new();
    private double _turretSeconds;
    /// <summary>Where it goes, from the flag: radians off the front, and metres.</summary>
    private double _turretAngle;
    private float _turretRadius;
    /// <summary>Turrets with an enemy on them, where we know of one.</summary>
    private List<BotTurret> _nests = [];
    /// <summary>The one the group is kept off by, for the tanks to go for.</summary>
    private BotPoint? _nest;
    private double _nestSeconds;
    private double? _startedAt;
    /// <summary>Where and when we lost someone, as long as it says something about who is near there.</summary>
    private readonly List<(BotPoint At, double Time)> _losses = new();
    /// <summary>The enemy tank our own go for, while the group is in contact with one.</summary>
    private BotPoint? _prey;
    private readonly HashSet<string> _campSquad = new();
    private readonly HashSet<string> _guards = new();
    /// <summary>Attackers and tanks sent home after enemies that got past, until that is over.</summary>
    private readonly HashSet<string> _returning = new();
    private readonly HomeWatch _watch = new();
    /// <summary>Which post each of those holding the flag has.</summary>
    private readonly Dictionary<string, int> _posts = new();
    private record Outpost(int Number, BotPoint Spot, double Angle, double Since, double Until);

    /// <summary>Where the others at home keep watch, tanks too.</summary>
    private readonly Dictionary<string, Outpost> _outposts = new();
    private int _outpostCount;
    private double _flagAlarmUntil = double.NegativeInfinity;
    /// <summary>Those on their posts, or on the last steps to them, looking out.</summary>
    private readonly HashSet<string> _facing = new();
    /// <summary>One tank stays at home, the only one too: an enemy one kills guards from beyond their sight. It sees further than what attacks, and holds the base while its crew lives.</summary>
    private string? _homeTank;
    private bool _tankStaysHome = true;
    /// <summary>Since when nobody is out attacking and nobody has come to our base.</summary>
    private double _quietSince;
    /// <summary>Enemy bases with nothing left to take, by index.</summary>
    private readonly HashSet<int> _deadBases = new();

    private AttackPlan _plan = null!;
    private bool _holds;
    /// <summary>When our base was last attacked.</summary>
    private double? _lastAttacked;
    /// <summary>
    /// Waiting for the first attack ends so long after it was beaten off; or when none has come in the time it takes
    /// to walk here from the nearest enemy base, stops and all, and up to so much longer.
    /// </summary>
    private const double HOLD_QUIET_SECONDS = 20;
    private const float HOLD_WALK_SPEED = 1.6f;
    private const double HOLD_LONGER = 60;
    private double? _holdUntil;
    /// <summary>They wait so far from the flag: whoever comes meets them all at once, before he can see it.</summary>
    private const float AMBUSH_OUT = 70f;
    /// <summary>The base this attack goes for, and what it goes by on the way; both until it is over.</summary>
    private int? _target;
    /// <summary>When someone was last out attacking.</summary>
    private double _attackedAt;
    private List<BotPoint>? _via;
    private float[]? _taste;
    /// <summary>The same for the guns, round the forests.</summary>
    private float[] _gunTaste = null!;
    private double _campGatherLeft = CAMP_GATHER_SECONDS;
    private int _shells;
    private double? _siegeSince;
    /// <summary>Enemy guns that look abandoned, and since when.</summary>
    private readonly Dictionary<string, (BotPoint At, double Since)> _abandoned = new();
    /// <summary>Our guns with too few on them and nobody coming, and since when.</summary>
    private readonly Dictionary<string, double> _shortGuns = new();

    private RouteFinder _routes = null!;
    private BotPoint? _camp;
    private bool _campDone;
    private double? _atCampSince;
    private bool _squadsPicked;
    private (int Base, double Since)? _waitingAt;
    private double _firedAt = double.NegativeInfinity;

    private BattleLine? _line;
    private int _lines;
    /// <summary>Where the group is, or null with nobody attacking.</summary>
    private BotPoint? _group;
    private double _gatherLeft = GATHER_SECONDS;
    private double _fellBackAt = double.NegativeInfinity;
    private double _lastTurn;
    /// <summary>Enemy vehicles near the group: where each stands, and since when without a fight.</summary>
    private readonly Dictionary<string, (BotPoint At, double Since)> _still = new();

    private BotTurnRequest _turn = null!;
    private List<BotOrder> _orders = null!;

    public ArmySetup Start(BotStartRequest request)
    {
        _routes = new RouteFinder(request.Map);
        _gunTaste = _routes.AvoidForest(null);
        _camp = request.Camp;
        _campDone = _camp == null;
        _plan = AttackPlan.Pick(_random, !_campDone, strategy);
        _holds = _plan.Holds || _plan.IsAirborne;
        _turretAngle = (_random.NextDouble() * 2 - 1) * TURRET_ARC * Math.PI / 180;
        _turretRadius = TURRET_MIN + (TURRET_MAX - TURRET_MIN) * _random.NextSingle();

        _tankStaysHome = !_plan.TanksAttack;
        _airlift = _plan.FliesToCamp && !_campDone ? AirliftStage.Waiting : AirliftStage.Over;
        _assault = _plan.IsAirborne ? AssaultStage.Waiting : AssaultStage.Over;
        return _plan.Army;
    }

    public List<BotOrder> Turn(BotTurnRequest turn)
    {
        _turn = turn;
        _orders = [];

        var home = turn.Bases.FirstOrDefault(b => b.IsMine);
        if (home == null)
            return _orders;

        _startedAt ??= turn.Time;
        Remember();
        _nests = turn.Turrets.Where(t => t.IsManned && turn.Units.All(u => u.Carrier != t.Id))
            // One only heard so far; of one we have seen we know better whether it is still manned.
            .Concat(turn.Enemies.Where(e => e.IsGunner && turn.Turrets.All(t => t.Position.DistanceTo(e.Position) > GUNNER_SPOT))
                .Select(e => new BotTurret { Id = e.Id, Position = e.Position, Progress = 1f, IsManned = true })).ToList();
        WatchFlak();
        var onFoot = turn.Units.Where(u => u.Kind == BotUnitKind.Soldier && u.State != BotUnitState.Inside && !_riders.Contains(u.Id)
            && !(IsAssaulting && _jumpers.Contains(u.Id))).ToList();
        LookForGuns();
        CrewVehicles(onFoot);
        var free = onFoot.Where(s => !_crews.ContainsKey(s.Id)).ToList();
        PickSquads(free, home);
        GoAllOut();
        bool attacked = IsAttacked(home);
        if (attacked)
            _lastAttacked = turn.Time;
        bool wasAssaulting = IsAssaulting;
        Assault(home, attacked);
        // Those who have just got their orders for it, or are just out of it, are led on from the next turn.
        if (IsAssaulting != wasAssaulting)
            free.RemoveAll(s => _jumpers.Contains(s.Id));
        bool wasAirlifting = IsAirlifting;
        Airlift(free, home);

        // On the turn they jump they aren't among the free yet.
        if (!wasAirlifting && !IsAirlifting)
            Recruit(free.Where(s => _campSquad.Contains(s.Id)).ToList());
        if (_assault == AssaultStage.Posted)
            FillGuards(free, home);
        // Those who are to fly defend the base until then.
        var guards = free.Where(s => _guards.Contains(s.Id) || _jumpers.Contains(s.Id)).ToList();
        var attackers = free.Where(s => !_campSquad.Contains(s.Id) && !_guards.Contains(s.Id) && !_jumpers.Contains(s.Id)).ToList();

        var tanks = turn.Units.Where(u => u.Kind == BotUnitKind.Tank && u.Passengers > 0).ToList();
        // An airborne attack takes the crate along.
        if (_assault is AssaultStage.Over or AssaultStage.Posted)
            RaiseTurret(guards, home, attacked);
        ArmSoldiers(attackers, guards, attacked);
        // Those who have theirs wait for the others, and so do the tanks: they set out together.
        bool isArming = attackers.Any(s => _arming.ContainsKey(s.Id)) && turn.Time - _startedAt < ARM_SECONDS;
        attackers.RemoveAll(s => _arming.ContainsKey(s.Id));
        guards.RemoveAll(s => _arming.ContainsKey(s.Id));
        if (_homeTank == null && tanks.Count > 0)
            _homeTank = tanks.MinBy(t => t.Position.DistanceTo(home.Position))!.Id;
        SendBack(attackers, tanks.Where(t => !_tankStaysHome || t.Id != _homeTank).ToList(), home, attacked);
        var recalled = attackers.Where(s => _returning.Contains(s.Id)
            // Those lying in wait fight as the group they are, unless the flag needs them.
            || (attacked && !(_holds && home.CaptureProgress <= 0f) && s.Position.DistanceTo(home.Position) < RECALL_RADIUS)).ToList();
        guards.AddRange(recalled);
        attackers = attackers.Except(recalled).ToList();
        WatchAttack(attackers);
        var homeTanks = tanks.Where(t => (_tankStaysHome && t.Id == _homeTank) || _returning.Contains(t.Id)
            || (attacked && t.Position.DistanceTo(home.Position) < TANK_RECALL_RADIUS)).ToList();
        tanks = tanks.Except(homeTanks).ToList();
        bool isRegrouping = _regroupSince != null;
        if (isRegrouping)
        {
            // Those of the next attack set out with the next turn.
            guards.AddRange(Regroup(attackers, free, home));
            attackers = [];
            homeTanks.AddRange(tanks);
            tanks = [];
        }
        if (_holds)
        {
            _holdUntil ??= turn.Time + HOLD_LONGER * _random.NextDouble()
                + turn.Bases.Where(b => !b.IsMine).Select(b => b.Position.DistanceTo(home.Position)).DefaultIfEmpty(0f).Min() / HOLD_WALK_SPEED;
            // While the helis' men are at it the others only have to keep our own base.
            _holds = attacked || _assault == AssaultStage.Posted || (_plan.IsAirborne ? _assault != AssaultStage.Over : !IsLate && (_lastAttacked is { } last ? turn.Time - last < HOLD_QUIET_SECONDS : turn.Time < _holdUntil));
        }
        // Half of the men are in the heli: two or three alone take no base.
        bool isWaiting = _holds || IsCampFlownTo;
        if (IsCampFlownTo)
        {
            guards.AddRange(attackers);
            attackers = [];
            homeTanks.AddRange(tanks);
            tanks = [];
        }
        Defend(guards, homeTanks, home);
        SallyOut(isWaiting || isArming || isRegrouping || attackers.Count > 0 || tanks.Count > 0 || attacked || _returning.Count > 0 || !_campDone
            || _assault != AssaultStage.Over);

        var guns = turn.Units.Where(u => u.Kind == BotUnitKind.Artillery && u.Passengers >= CREW).ToList();
        if (attackers.Count + tanks.Count > 0 || _assault != AssaultStage.Over)
            _attackedAt = turn.Time;
        else if (turn.Time - _attackedAt > ATTACK_OVER_SECONDS)
            // Over, and not only called home for a moment: the next one goes another way.
            (_target, _via) = (null, null);
        var target = PickTarget(home, attackers.Concat(turn.Units.Where(u => _assault == AssaultStage.Landed && _jumpers.Contains(u.Id))).ToList());
        if (target is { } next && _via == null && attackers.Count + tanks.Count > 0)
            PickApproach(home.Position, turn.Bases[next].Position);
        _group = null;
        _prey = null;
        _nest = null;
        if (isArming)
        {
            Scout(home, null, attacked);
            FireGuns(null);
            _lastTurn = turn.Time;
            return _orders;
        }
        if (_assault == AssaultStage.Posted)
            WaitAtPost(attackers, tanks, guns, home);
        else if (_holds && attackers.Count > 0)
        {
            var front = Towards(home.Position, _routes.Middle);
            LeadGroup(attackers, tanks, guns, home, _routes.Middle, -1,
                _routes.OpenNear(new BotPoint(home.Position.X + front.X * AMBUSH_OUT, home.Position.Y + front.Y * AMBUSH_OUT)));
        }
        else if (target is { } index && attackers.Count > 0)
            LeadGroup(attackers, tanks, guns, home, turn.Bases[index].Position, index);
        else
        {
            _line = null;
            // Nothing left to take: what is left of the enemies is somewhere out there.
            if (target == null)
                Hunt(attackers, home);
        }

        var goal = target is { } t ? turn.Bases[t].Position : home.Position;
        for (int i = 0; i < tanks.Count; i++)
            DriveTank(tanks[i], (i - (tanks.Count - 1) / 2f) * TANK_SPACING, goal, target != null);
        var lead = _group ?? (tanks.Count > 0 ? MiddleOf(tanks.Select(t => t.Position).ToList()) : null);
        for (int i = 0; i < guns.Count; i++)
            if (_assault == AssaultStage.Posted)
                MovePostedGun(guns[i], home);
            else
                MoveGun(guns[i], lead, goal, home, (i - (guns.Count - 1) / 2f) * TANK_SPACING);
        FireGuns(target is { } shelled && (lead != null || _assault == AssaultStage.Posted) ? turn.Bases[shelled].Position : null);
        Scout(home, target is { } scouted ? turn.Bases[scouted].Position : null, attacked);
        // Last: a gun told to fire or move after it would keep its crew.
        LeaveGuns(home);
        _lastTurn = turn.Time;
        return _orders;
    }

    /// <summary>Forgets the dead, and notes who is getting anywhere.</summary>
    private void Remember()
    {
        var alive = _turn.Units.ToDictionary(u => u.Id);
        foreach (var id in _memory.Keys.Where(id => !alive.ContainsKey(id)).ToList())
        {
            // A vehicle also goes by being left; only men are sure to be dead.
            if (_memory[id].IsSoldier)
                _losses.Add((_memory[id].At, _turn.Time));
            _memory.Remove(id);
        }
        _losses.RemoveAll(l => _turn.Time - l.Time > HARMLESS_SECONDS);
        _campSquad.RemoveWhere(id => !alive.ContainsKey(id));
        _guards.RemoveWhere(id => !alive.ContainsKey(id));
        _returning.RemoveWhere(id => !alive.ContainsKey(id));

        foreach (var unit in _turn.Units)
        {
            if (!_memory.TryGetValue(unit.Id, out var memory))
                _memory[unit.Id] = memory = new Memory { IsSoldier = unit.Kind == BotUnitKind.Soldier, At = unit.Position, AtSince = _turn.Time };
            if (memory.At.DistanceTo(unit.Position) > STUCK_DISTANCE || unit.State is not (BotUnitState.Moving or BotUnitState.Patrolling))
            {
                memory.At = unit.Position;
                memory.AtSince = _turn.Time;
            }
        }
    }

    #region Vehicles

    /// <summary>
    /// Finds enemy guns with nobody on them. The crew works in the open, so one looked at from near
    /// without a man beside it is empty, or its last man stands hidden behind it.
    /// </summary>
    private void LookForGuns()
    {
        var guns = _turn.Enemies.Where(e => e.Kind == BotUnitKind.Artillery).ToDictionary(e => e.Id);
        foreach (var (id, seen) in _abandoned.ToList())
            if (!guns.TryGetValue(id, out var gun) || gun.Position.DistanceTo(seen.At) > STUCK_DISTANCE || HasCrew(gun))
                _abandoned.Remove(id);
        foreach (var gun in guns.Values.Where(g => g.InSight && !HasCrew(g)
                     && _turn.Units.Any(u => u.Position.DistanceTo(g.Position) < GUN_LOOK)))
            _abandoned.TryAdd(gun.Id, (gun.Position, _turn.Time));
    }

    private bool HasCrew(BotEnemy gun) => _turn.Enemies.Any(e => e.Kind == BotUnitKind.Soldier
        && (e.InSight || e.Age < CONTACT_SECONDS) && e.Position.DistanceTo(gun.Position) < CREW_SPOTS);

    private bool IsEnemyNear(BotPoint at, float radius) =>
        _turn.Enemies.Any(e => e.Kind == BotUnitKind.Soldier && IsFresh(e) && e.Position.DistanceTo(at) < radius);

    private void CrewVehicles(List<BotUnit> onFoot)
    {
        var vehicles = _turn.Units.Where(u => u.Kind != BotUnitKind.Soldier).Select(u => (u.Id, u.Kind, u.Position, Aboard: u.Passengers, IsOurs: true))
            .Concat(_turn.Vehicles.Select(v => (v.Id, v.Kind, v.Position, Aboard: 0, IsOurs: true)))
            .Concat(_abandoned.Where(g => _turn.Time - g.Value.Since is > GUN_LOOK_SECONDS and < GUN_TAKE_SECONDS)
                .Select(g => (Id: g.Key, Kind: BotUnitKind.Artillery, Position: g.Value.At, Aboard: 0, IsOurs: false)))
            .Where(v => v.Kind is BotUnitKind.Tank or BotUnitKind.Artillery && v.Aboard < CREW)
            .Where(v => !(DoesGunWait && v.Kind == BotUnitKind.Artillery && v.IsOurs))
            // Nobody gets onto a gun under fire: there he can't shoot back.
            .Where(v => v.Kind == BotUnitKind.Tank || !IsEnemyNear(v.Position, GUN_CLEAR))
            .DistinctBy(v => v.Id).ToList();

        // Off the list: those aboard, dead, or whose vehicle is full or gone.
        foreach (var (soldier, vehicle) in _crews.ToList())
            if (onFoot.All(s => s.Id != soldier) || vehicles.All(v => v.Id != vehicle))
                _crews.Remove(soldier);

        foreach (var vehicle in vehicles)
        {
            bool isGun = vehicle.Kind == BotUnitKind.Artillery;
            int wanted = CREW - vehicle.Aboard - _crews.Values.Count(v => v == vehicle.Id);
            int spare = onFoot.Count - _crews.Count - (isGun ? GUN_MIN_ON_FOOT : MIN_ON_FOOT);
            float reach = isGun && vehicle.IsOurs ? GUN_CREW_REACH : CREW_REACH;
            var nearest = onFoot.Where(s => !_crews.ContainsKey(s.Id) && s.State != BotUnitState.Fighting && s.Position.DistanceTo(vehicle.Position) < reach)
                .OrderBy(s => s.Position.DistanceTo(vehicle.Position)).Take(Math.Min(wanted, spare)).ToList();
            // One or two at a gun are no use to anyone.
            if (isGun && nearest.Count < wanted)
                continue;
            foreach (var soldier in nearest)
            {
                _crews[soldier.Id] = vehicle.Id;
                _campSquad.Remove(soldier.Id);
                _guards.Remove(soldier.Id);
                _arming.Remove(soldier.Id);
            }
        }

        foreach (var crew in _crews.GroupBy(c => c.Value))
        {
            var men = crew.Select(c => onFoot.First(s => s.Id == c.Key)).ToList();
            var vehicle = vehicles.First(v => v.Id == crew.Key);
            if (!vehicle.IsOurs)
            {
                // Ready to fight until they are there: on a Board order they wouldn't.
                foreach (var man in men.Where(m => m.Position.DistanceTo(vehicle.Position) > GUN_TAKE_REACH))
                    StandAt(man, vehicle.Position, $"take {vehicle.Id}", GUN_TAKE_REACH);
                men.RemoveAll(m => m.Position.DistanceTo(vehicle.Position) > GUN_TAKE_REACH || m.State == BotUnitState.Fighting);
            }
            var told = men.Where(s => s.State != BotUnitState.Boarding && IsNews(s, $"board {crew.Key}")).Select(s => s.Id).ToList();
            if (told.Count > 0)
                _orders.Add(new BotOrder { Kind = BotOrderKind.Board, Units = told, Target = crew.Key });
        }
    }

    /// <summary>
    /// Gets crews off guns where they are only waiting to die: with an enemy right there, or with too
    /// few left and nobody coming. They get back on once it is clear and there are enough of them.
    /// </summary>
    private void LeaveGuns(BotBase home)
    {
        var guns = _turn.Units.Where(u => u.Kind == BotUnitKind.Artillery && u.Passengers > 0).ToList();
        foreach (var id in _shortGuns.Keys.Where(id => guns.All(g => g.Id != id)).ToList())
            _shortGuns.Remove(id);
        foreach (var gun in guns)
        {
            bool isShort = gun.Passengers < CREW && !IsWaitingForCrew(gun);
            if (!isShort)
                _shortGuns.Remove(gun.Id);
            else
                _shortGuns.TryAdd(gun.Id, _turn.Time);
            var enemy = _turn.Enemies.Where(e => e.Kind == BotUnitKind.Soldier && IsFresh(e)).MinBy(e => e.Position.DistanceTo(gun.Position));
            bool isOverrun = enemy != null && enemy.Position.DistanceTo(gun.Position) < GUN_OVERRUN;
            if ((isOverrun || (isShort && _turn.Time - _shortGuns[gun.Id] > SHORT_GUN_SECONDS)) && IsNews(gun, $"leave {(int)(_turn.Time / REPEAT_SECONDS)}"))
                GetOff(gun, isOverrun ? enemy!.Position : home.Position);
        }
    }

    private void GetOff(BotUnit gun, BotPoint towards)
    {
        // They only get off once it stands, so it stops here first.
        if (gun.State == BotUnitState.Moving)
            _orders.Add(new BotOrder { Kind = BotOrderKind.Move, Units = [gun.Id], Points = [gun.Position] });
        _orders.Add(new BotOrder { Kind = BotOrderKind.Exit, Units = [gun.Id], Points = [towards] });
        // With no attack to join they go home.
        if (_group == null)
            foreach (var man in _turn.Units.Where(u => u.Carrier == gun.Id))
                _guards.Add(man.Id);
    }

    private bool IsWaitingForCrew(BotUnit vehicle) => _crews.ContainsValue(vehicle.Id);

    private void DriveTank(BotUnit tank, float across, BotPoint goal, bool attacking)
    {
        if (IsWaitingForCrew(tank) || tank.State == BotUnitState.Fighting)
            return;

        if (_group is not { } group)
        {
            // Nobody on foot is left to take the base: the crew does it.
            if (attacking && tank.Position.DistanceTo(goal) < AT_BASE)
            {
                if (IsNews(tank, "get out"))
                    _orders.Add(new BotOrder { Kind = BotOrderKind.Exit, Units = [tank.Id], Points = [goal] });
            }
            else if (tank.Position.DistanceTo(goal) > AT_BASE)
                PatrolTo(tank, attacking ? NextOnWay(tank.Position, goal) : goal, $"alone {(int)(_turn.Time / 30)}");
            return;
        }

        // An enemy tank, or a turret's gunner, is for ours to deal with: near enough to fire at it, not nearer.
        if ((_prey ?? _nest) is { } prey)
        {
            if (tank.Position.DistanceTo(prey) > TANK_DUEL + TANK_SLACK)
            {
                var back = Towards(prey, tank.Position);
                PatrolTo(tank, _routes.OpenNear(new BotPoint(prey.X + back.X * TANK_DUEL, prey.Y + back.Y * TANK_DUEL)), $"duel {(int)(_turn.Time / TANK_REPEAT)}");
            }
            return;
        }

        var station = group;
        if (_line is { } line)
        {
            // Level with where the men are, not where they are going: it is twice as fast.
            float lead = line.Stance == Stance.FallBack ? 0f : TANK_LEAD;
            if (line.Stance is Stance.March or Stance.Press)
                // By the time it gets there they have come this much further.
                lead += TANK_SLACK;
            station = new BotPoint(group.X + line.Facing.X * lead - line.Facing.Y * across, group.Y + line.Facing.Y * lead + line.Facing.X * across);
        }
        if (tank.Position.DistanceTo(station) > TANK_SLACK)
            PatrolTo(tank, station, $"level {_line?.Number} {(int)(_turn.Time / TANK_REPEAT)}");
    }

    /// <summary>
    /// Far behind whoever attacks, but near enough to shell what they meet and the base they are going
    /// for. With no attack left it goes home, where the guards see for it and it is safe behind them.
    /// </summary>
    private void MoveGun(BotUnit gun, BotPoint? lead, BotPoint goal, BotBase home, float across)
    {
        if (gun.State == BotUnitState.Fighting || IsEnemyNear(gun.Position, GUN_OVERRUN))
            return;
        // It can't fire on the move, and from here it reaches them, unless trees are in the way.
        var inRange = _turn.Enemies.Where(e => !e.IsFlying && IsFresh(e) && InGunRange(gun, e.Position)).ToList();
        if (inRange.Any(e => _routes.CanShell(gun.Position, e.Position)))
            return;
        if (inRange.MinBy(e => e.Position.DistanceTo(gun.Position)) is { } hidden)
        {
            LeaveTrees(gun, hidden.Position);
            return;
        }
        // Nor on from where it reaches the turret the group waits for.
        if (_nest is { } nest && InGunRange(gun, nest))
        {
            LeaveTrees(gun, nest);
            return;
        }

        if (lead is not { } group)
        {
            var back = Towards(_routes.Middle, home.Position);
            var spot = _routes.ClearingNear(new BotPoint(home.Position.X + back.X * GUN_BEHIND_FLAG - back.Y * across, home.Position.Y + back.Y * GUN_BEHIND_FLAG + back.X * across), _routes.Middle);
            if (gun.Position.DistanceTo(spot) > TANK_SLACK && IsNews(gun, "home"))
                _orders.Add(new BotOrder { Kind = BotOrderKind.Move, Units = [gun.Id], Points = _routes.Find(gun.Position, spot, _gunTaste) });
            return;
        }

        // Once the group is at the base's door, the base is what counts.
        float toGoal = group.DistanceTo(goal);
        bool isAtDoor = toGoal < SIEGE_DISTANCE + BOUND / 2;
        if (isAtDoor ? gun.Position.DistanceTo(goal) < GUN_TO_BASE + TANK_SLACK : gun.Position.DistanceTo(group) < GUN_BEHIND + GUN_SLACK)
        {
            if (gun.State != BotUnitState.Moving)
                LeaveTrees(gun, goal, isAtDoor ? GUN_TO_BASE + TANK_SLACK : float.PositiveInfinity);
            return;
        }
        var way = Shorten(_routes.Find(gun.Position, isAtDoor ? goal : group, _gunTaste), gun.Position, isAtDoor ? GUN_TO_BASE : GUN_BEHIND);
        if (way.Count == 0)
            return;
        // It may have to stop and fire there: not among trees.
        var stop = _routes.ClearingNear(way[^1], goal, isAtDoor ? GUN_TO_BASE + TANK_SLACK : float.PositiveInfinity);
        if (stop != way[^1])
            way = _routes.Find(gun.Position, stop, _gunTaste);
        if (gun.Position.DistanceTo(stop) > STUCK_DISTANCE && IsNews(gun, isAtDoor ? "shell the base" : $"behind {(int)(group.X / GUN_SLACK)} {(int)(group.Y / GUN_SLACK)}"))
            _orders.Add(new BotOrder { Kind = BotOrderKind.Move, Units = [gun.Id], Points = way });
    }

    /// <summary>Takes a gun that has trees in its way to the nearest place where it has none.</summary>
    private void LeaveTrees(BotUnit gun, BotPoint target, float range = float.PositiveInfinity)
    {
        if (_routes.CanShell(gun.Position, target))
            return;
        var spot = _routes.ClearingNear(gun.Position, target, range);
        if (gun.Position.DistanceTo(spot) > STUCK_DISTANCE && IsNews(gun, "out of the trees"))
            _orders.Add(new BotOrder { Kind = BotOrderKind.Move, Units = [gun.Id], Points = _routes.Find(gun.Position, spot, _gunTaste) });
    }

    private static bool IsFresh(BotEnemy enemy) => enemy.InSight || enemy.Age < FRESH_SECONDS;

    /// <summary>In range, and no trees in the way.</summary>
    private bool CanHit(BotUnit gun, BotPoint at) => InGunRange(gun, at) && _routes.CanShell(gun.Position, at);

    private static bool InGunRange(BotUnit gun, BotPoint at) =>
        gun.Position.DistanceTo(at) is >= GUN_MIN_RANGE and <= GUN_MAX_RANGE;

    /// <summary>
    /// The Fire order is the whole team's: every gun in reach shells the one spot. Best at someone in
    /// sight, else where one was seen last, else at the base about to be attacked.
    /// </summary>
    private void FireGuns(BotPoint? enemyBase)
    {
        if (_turn.Time - _firedAt < GUN_RELOAD_SECONDS)
            return;
        var guns = _turn.Units.Where(u => u.Kind == BotUnitKind.Artillery && u.Passengers >= CREW).ToList();
        // Not at a gun our men are about to take, nor at a heli in the air: the shell bursts on the ground below.
        var known = _turn.Enemies.Where(e => !e.IsFlying && (IsFresh(e) || e.Age < (e.Kind == BotUnitKind.Artillery ? GUESS_GUN_SECONDS : GUESS_SECONDS))
            && !_crews.ContainsValue(e.Id))
            // A turret stays where it is: always worth a shell, as much as a vehicle in sight.
            .Concat(_nests.Select(n => new BotEnemy { Id = n.Id, Kind = BotUnitKind.Artillery, Position = n.Position, InSight = true })).ToList();
        var best = known
            .Where(e => guns.Any(g => CanHit(g, e.Position)) && _turn.Units.All(u => IsOverhead(u) || u.Position.DistanceTo(e.Position) > SHELL_SAFETY))
            .OrderByDescending(IsFresh)
            .ThenByDescending(e => (e.Kind == BotUnitKind.Soldier ? 1 : 4) + known.Count(o => o.Position.DistanceTo(e.Position) < 10f))
            .FirstOrDefault();
        if (best == null)
        {
            // It stops a gun on the move, so only once those that reach it are where they belong.
            if (enemyBase is not { } flag || _line?.Stance is Stance.Hold or Stance.Press or Stance.FallBack
                || _turn.Units.Any(u => !IsOverhead(u) && u.Position.DistanceTo(flag) < SHELLED_SAFETY))
                return;
            var ready = guns.Where(g => CanHit(g, flag) && g.Position.DistanceTo(flag) + SHELLED_RADIUS < GUN_MAX_RANGE).ToList();
            if (ready.Count == 0 || ready.Any(g => g.State != BotUnitState.Idle))
                return;
            double angle = _random.NextDouble() * Math.Tau;
            float off = SHELLED_RADIUS * MathF.Sqrt(_random.NextSingle());
            _firedAt = _turn.Time;
            _shells += ready.Count;
            _orders.Add(new BotOrder { Kind = BotOrderKind.Fire, Points = [_routes.OpenNear(new BotPoint(flag.X + off * (float)Math.Cos(angle), flag.Y + off * (float)Math.Sin(angle)))] });
            return;
        }

        _firedAt = _turn.Time;
        _orders.Add(new BotOrder { Kind = BotOrderKind.Fire, Points = [_routes.OpenNear(best.Position)] });
    }

    #endregion

    #region The group

    /// <summary>Which way this attack goes: by the camp or by some spot off the straight line, and with a taste of its own in between.</summary>
    private void PickApproach(BotPoint from, BotPoint goal)
    {
        bool likesCoast = _random.NextSingle() < COAST_CHANCE;
        _taste = _routes.PickTaste(_random, likesCoast);
        _gunTaste = _routes.AvoidForest(_taste);
        _shells = 0;
        _nestSeconds = 0;
        _siegeSince = null;
        _gatherLeft = GATHER_SECONDS;
        if (_plan.ViaCamp && !_campDone)
        {
            _via = [_camp!.Value];
            return;
        }
        float side = (_random.NextSingle() * 2 - 1) * _plan.Detour;
        var spot = new BotPoint((from.X + goal.X) / 2 - side * (goal.Y - from.Y), (from.Y + goal.Y) / 2 + side * (goal.X - from.X));
        _via = [likesCoast ? _routes.OpenNear(spot) : _routes.Inland(spot)];
    }

    /// <summary>Where someone attacking goes next: what is still ahead of the points to go by, or the goal.</summary>
    private BotPoint NextOnWay(BotPoint at, BotPoint goal)
    {
        while (_via is [var via, ..] && (at.DistanceTo(via) < VIA_RADIUS || at.DistanceTo(goal) < via.DistanceTo(goal)))
            _via.RemoveAt(0);
        return _via is [var next, ..] ? next : goal;
    }

    private List<BotPoint> Way(BotPoint from, BotPoint to) => _routes.Find(from, to, _taste);

    /// <summary>Whether the group has something to wait for where it is: the recruits, or the guns.</summary>
    private bool WaitsOnWay(BotPoint middle, List<BotUnit> guns, BotPoint goal)
    {
        if (IsLate)
            return false;
        double passed = _turn.Time - _lastTurn;
        if (_plan.ViaCamp && !_campDone && _campGatherLeft > 0 && middle.DistanceTo(_camp!.Value) < VIA_RADIUS)
        {
            _campGatherLeft -= passed;
            return true;
        }
        if (_shells >= _plan.Shells || guns.Count == 0 || middle.DistanceTo(goal) > SIEGE_DISTANCE)
            return false;
        _siegeSince ??= _turn.Time;
        return _turn.Time - _siegeSince < SIEGE_SECONDS;
    }

    private void LeadGroup(List<BotUnit> attackers, List<BotUnit> tanks, List<BotUnit> guns, BotBase home, BotPoint goal, int index, BotPoint? ambush = null)
    {
        // The most who are together; recruits and men from the base come after them.
        var men = attackers.Select(a => attackers.Where(o => o.Position.DistanceTo(a.Position) < GROUP_RADIUS).ToList())
            .MaxBy(near => near.Count)!;
        var middle = MiddleOf(men.Select(m => m.Position).ToList());
        _group = middle;

        var behind = attackers.Except(men).ToList();
        foreach (var soldier in behind)
            if (soldier.State != BotUnitState.Fighting)
                PatrolTo(soldier, middle, $"join {(int)(_turn.Time / 30)}");

        var enemies = _turn.Enemies
            .Where(e => (e.InSight || e.Age < CONTACT_SECONDS) && e.Position.DistanceTo(middle) < CONTACT_RADIUS).ToList();
        bool fighting = men.Concat(tanks).Any(u => u.State == BotUnitState.Fighting);
        enemies.RemoveAll(e => e.Kind != BotUnitKind.Soldier && IsHarmless(e, fighting));
        if (ambush is { } spot && enemies.Count == 0)
        {
            if (_line is not { Stance: Stance.Gather } waiting || waiting.Middle != spot || men.Any(m => !waiting.TryGetPlace(m.Id, out _)))
                _line = new BattleLine(Stance.Gather, ++_lines, _turn.Time, spot, Towards(home.Position, spot), men, _routes.OpenNear);
            foreach (var soldier in men)
                if (_line.TryGetPlace(soldier.Id, out var post))
                    StandAt(soldier, post, $"ambush {_line.Number}", 3f);
            return;
        }
        bool keepsOff = KeepsOff(men, tanks, guns, enemies, middle, goal);
        if (!keepsOff && middle.DistanceTo(goal) < (enemies.Count == 0 ? ASSAULT : ON_BASE))
        {
            _line = null;
            foreach (var soldier in men)
                HoldGround(soldier, goal, $"attack {index}");
            return;
        }

        var enemyTanks = enemies.Where(e => e.Kind == BotUnitKind.Tank).ToList();
        var stance = keepsOff ? Stance.KeepOff : enemies.Count == 0 && WaitsOnWay(middle, guns, goal) ? Stance.Gather : PickStance(men, behind, tanks, enemies, enemyTanks, middle);
        if (enemyTanks.Count > 0 && stance != Stance.FallBack)
            _prey = enemyTanks.MinBy(e => e.Position.DistanceTo(middle))!.Position;
        if (_line == null || NeedsNewLine(_line, stance, middle))
            _line = DrawLine(stance, men, enemies, guns, middle, home, goal);

        foreach (var soldier in men)
        {
            if (soldier.State is BotUnitState.Boarding or BotUnitState.Busy
                || (soldier.State == BotUnitState.Fighting && _line.Stance != Stance.FallBack))
                continue;
            // One who has only just come up takes a place in the next line.
            if (!_line.TryGetPlace(soldier.Id, out var place) || (_line.Stance == Stance.Press && _prey != null && !soldier.HasGrenade)
                || !IsNews(soldier, $"line {_line.Number}"))
                // Without a grenade he is no use nearer to a tank, only a target.
                continue;
            if (_line.Stance == Stance.Press && _prey is { } prey)
            {
                // Right up to it, as far apart as in the line: its middle stays behind with the others.
                var back = Towards(prey, middle);
                place = _routes.OpenNear(new BotPoint(prey.X + back.X * THROW_FROM + place.X - _line.Middle.X, prey.Y + back.Y * THROW_FROM + place.Y - _line.Middle.Y));
            }
            _orders.Add(new BotOrder
            {
                Kind = _line.Stance == Stance.FallBack ? BotOrderKind.Move : BotOrderKind.Patrol,
                Units = [soldier.Id],
                Points = _line.Stance is Stance.March or Stance.FallBack ? Way(soldier.Position, place) : [place],
            });
        }
    }

    /// <summary>
    /// Whether the men wait out of reach of a turret in their way: while there is a tank or a gun to
    /// deal with it, nobody is upon them, and it hasn't taken too long. Sets _nest.
    /// </summary>
    private bool KeepsOff(List<BotUnit> men, List<BotUnit> tanks, List<BotUnit> guns, List<BotEnemy> enemies, BotPoint middle, BotPoint goal)
    {
        var nest = _nests.Where(n => n.Position.DistanceTo(middle) < NEST_NEAR).MinBy(n => n.Position.DistanceTo(middle));
        if (nest == null || _nestSeconds > NEST_SECONDS || men.Any(m => m.Position.DistanceTo(nest.Position) < NEST_FIGHT)
            || enemies.Any(e => men.Any(m => m.Position.DistanceTo(e.Position) < (e.Kind == BotUnitKind.Tank ? TANK_REACH : e.InSight ? NEST_FIGHT : 0f)))
            || !(tanks.Any(t => t.Position.DistanceTo(middle) < GATHER_RADIUS) || guns.Any(g => InGunRange(g, nest.Position))))
            return false;
        _nestSeconds += _turn.Time - _lastTurn;
        _nest = nest.Position;
        return true;
    }

    /// <summary>An empty vehicle looks like a manned one; only that nothing ever comes of it gives it away.</summary>
    private bool IsHarmless(BotEnemy vehicle, bool fighting)
    {
        if (_still.TryGetValue(vehicle.Id, out var still) && still.At.DistanceTo(vehicle.Position) < STUCK_DISTANCE
            // Men who can't hurt a tank don't fight it, they only die: that is no empty one.
            && !_losses.Any(l => l.Time > still.Since && l.At.DistanceTo(vehicle.Position) < LOSS_RADIUS))
        {
            // Once it is known to be empty, a fight with others doesn't make it dangerous.
            if (_turn.Time - still.Since > HARMLESS_SECONDS)
                return true;
            if (!fighting)
            {
                if (_turn.Units.All(u => IsOverhead(u) || u.Position.DistanceTo(vehicle.Position) > TANK_FIRE))
                    _still[vehicle.Id] = (still.At, still.Since + (_turn.Time - _lastTurn) * (1 - UNTESTED));
                return false;
            }
        }
        _still[vehicle.Id] = (vehicle.Position, _turn.Time);
        return false;
    }

    private Stance PickStance(List<BotUnit> men, List<BotUnit> behind, List<BotUnit> tanks, List<BotEnemy> enemies, List<BotEnemy> enemyTanks, BotPoint middle)
    {
        if (enemies.Count == 0)
        {
            if (_gatherLeft <= 0 || behind.Count(b => b.Position.DistanceTo(middle) < GATHER_RADIUS) < 3)
                return Stance.March;
            _gatherLeft -= _turn.Time - _lastTurn;
            return Stance.Gather;
        }

        bool isInNestReach = _nests.Any(n => men.Any(m => m.Position.DistanceTo(n.Position) < NEST_REACH - TANK_SLACK));
        // Away from a tank or a turret all the way, or they would stop in the middle of its field of fire.
        if (_line is { Stance: Stance.FallBack } away && (enemyTanks.Count > 0 || isInNestReach)
            && middle.DistanceTo(away.Middle) > TANK_SLACK && _turn.Time - away.Since < TANK_FALL_BACK_SECONDS)
            return Stance.FallBack;
        // No sooner than it can have made a difference.
        if (_line is { Stance: Stance.Hold or Stance.Press or Stance.FallBack } line && _turn.Time - line.Since < STANCE_SECONDS)
            return line.Stance;

        int ourTanks = tanks.Count(t => t.Position.DistanceTo(middle) < GROUP_RADIUS);
        float ours = men.Count + TANK_WORTH * ourTanks;
        // A tank's commander in his hatch is seen as a soldier of his own.
        var vehicles = enemies.Where(e => e.Kind != BotUnitKind.Soldier).ToList();
        // A heli has no weapon.
        float theirs = TANK_WORTH * enemyTanks.Count
            + enemies.Count(e => e.Kind == BotUnitKind.Soldier && vehicles.All(v => v.Position.DistanceTo(e.Position) > 3f))
            + NEST_WORTH * _nests.Count(n => n.Position.DistanceTo(middle) < NEST_REACH);
        if (enemyTanks.Count > 0)
            return PickTankStance(men, ourTanks, enemyTanks, middle, ours >= theirs);
        if (ours >= theirs * PRESS_ODDS)
            return Stance.Press;
        // Within a turret's reach standing still is the worst they can do: at it, or out of there.
        if (isInNestReach)
            return ours >= theirs || _turn.Time - _fellBackAt <= FALL_BACK_PAUSE ? Stance.Press : Stance.FallBack;
        if (ours < theirs * FALL_BACK_ODDS && _turn.Time - _fellBackAt > FALL_BACK_PAUSE)
            return Stance.FallBack;
        return Stance.Hold;
    }

    /// <summary>
    /// With a tank against them it isn't how many they are, but what they have that hurts it: grenades
    /// and tanks of their own. Enough of it, and those with grenades close in - from where it reaches
    /// them and they don't reach it, standing still is the worst they can do.
    /// </summary>
    private Stance PickTankStance(List<BotUnit> men, int ourTanks, List<BotEnemy> enemyTanks, BotPoint middle, bool isEven)
    {
        int grenades = men.Count(m => m.HasGrenade);
        int rockets = men.Count(m => m.HasRocket);
        // He fires by himself, from beyond where it sees men, once he has it in view.
        if (rockets > 0 && _line is not { Stance: Stance.Press } && !(_line is { Stance: Stance.Hold } line && _turn.Time - line.Since > ROCKET_WAIT_SECONDS))
            return Stance.Hold;
        // On the way in already: whoever is left goes through with it, turning back costs as much.
        float needed = _line?.Stance == Stance.Press ? 1f : GRENADES_PER_TANK;
        if (ourTanks + rockets + grenades / needed >= enemyTanks.Count)
            return grenades >= needed && (isEven || needed == 1f) ? Stance.Press : Stance.Hold;
        bool isInReach = enemyTanks.Any(t => men.Any(m => m.Position.DistanceTo(t.Position) < TANK_REACH));
        return isInReach && _turn.Time - _fellBackAt > TANK_FALL_BACK_SECONDS ? Stance.FallBack : Stance.Hold;
    }

    private bool NeedsNewLine(BattleLine line, Stance stance, BotPoint middle)
    {
        if (line.Stance != stance)
            return true;
        double age = _turn.Time - line.Since;
        return stance switch
        {
            // Before they get there, so that they don't stop at every bound.
            Stance.March => middle.DistanceTo(line.Middle) < BOUND / 4 || age > BOUND_SECONDS,
            Stance.Press => age > STANCE_SECONDS,
            // Still a tank after them: on from here.
            Stance.FallBack => age > TANK_FALL_BACK_SECONDS,
            _ => false,
        };
    }

    private BattleLine DrawLine(Stance stance, List<BotUnit> men, List<BotEnemy> enemies, List<BotUnit> guns, BotPoint middle, BotBase home, BotPoint goal)
    {
        var to = middle;
        var facing = _line?.Facing ?? Towards(middle, goal);
        switch (stance)
        {
            case Stance.March:
                to = Along(Way(middle, NextOnWay(middle, goal)), middle, BOUND);
                facing = Towards(middle, to);
                break;
            case Stance.KeepOff:
                facing = Towards(middle, _nest!.Value);
                if (middle.DistanceTo(_nest.Value) < NEST_REACH)
                    to = new BotPoint(_nest.Value.X - facing.X * NEST_REACH, _nest.Value.Y - facing.Y * NEST_REACH);
                break;
            case Stance.Hold or Stance.Press or Stance.FallBack:
                var them = MiddleOf(enemies.Select(e => e.Position).ToList());
                facing = Towards(middle, them);
                if (stance == Stance.Press)
                    to = Along([them], middle, PRESS_BOUND);
                else if (stance == Stance.FallBack)
                {
                    _fellBackAt = _turn.Time;
                    var gun = guns.MinBy(g => g.Position.DistanceTo(middle));
                    to = Along(_routes.Find(middle, gun?.Position ?? home.Position), middle, FALL_BACK_BOUND);
                }
                break;
        }
        return new BattleLine(stance, ++_lines, _turn.Time, to, facing, men, _routes.OpenNear);
    }

    private static BotPoint MiddleOf(List<BotPoint> points) => new(points.Average(p => p.X), points.Average(p => p.Y));

    private static BotPoint Towards(BotPoint from, BotPoint to)
    {
        float length = from.DistanceTo(to);
        return length < 0.01f ? new BotPoint(1f, 0f) : new BotPoint((to.X - from.X) / length, (to.Y - from.Y) / length);
    }

    /// <summary>The point so far along a way, or its end.</summary>
    private static BotPoint Along(List<BotPoint> way, BotPoint from, float distance)
    {
        foreach (var point in way)
        {
            float leg = from.DistanceTo(point);
            if (leg > distance)
            {
                var ahead = Towards(from, point);
                return new BotPoint(from.X + ahead.X * distance, from.Y + ahead.Y * distance);
            }
            distance -= leg;
            from = point;
        }
        return from;
    }

    /// <summary>A way without its last so many metres; empty if it isn't longer than that.</summary>
    private static List<BotPoint> Shorten(List<BotPoint> way, BotPoint from, float cut)
    {
        float length = 0f;
        var at = from;
        foreach (var point in way)
        {
            length += at.DistanceTo(point);
            at = point;
        }
        float left = length - cut;
        if (left <= 0f)
            return [];

        var kept = new List<BotPoint>();
        at = from;
        foreach (var point in way)
        {
            float leg = at.DistanceTo(point);
            if (leg >= left)
            {
                kept.Add(Along([point], at, left));
                break;
            }
            kept.Add(point);
            left -= leg;
            at = point;
        }
        return kept;
    }

    #endregion

    #region On foot

    private void PickSquads(List<BotUnit> free, BotBase home)
    {
        // Once the crews are off, so that who is left is really free.
        if (!_squadsPicked)
        {
            _squadsPicked = true;
            // In a battle picked up half way there may be nobody at home any more.
            if (!_campDone)
                foreach (var soldier in free.OrderBy(s => s.Position.DistanceTo(_camp!.Value)).Take(Math.Min(_plan.CampSquad, free.Count / 3)))
                    _campSquad.Add(soldier.Id);
            _wentToCamp = _campSquad.Count > 0 || IsAirlifting;
            foreach (var soldier in free.Where(s => !_campSquad.Contains(s.Id)).OrderBy(s => s.Position.DistanceTo(home.Position))
                         .Take(Math.Min(_plan.Guards, (int)Math.Ceiling(free.Count * GUARD_SHARE))))
                _guards.Add(soldier.Id);
            if (_plan.IsAirborne)
                PickJumpers(free);
        }
    }

    /// <summary>
    /// Each rocket gets a man, an attacker or with RocketsAtHome a guard. Then it
    /// sends those without a grenade to the nearest crate that still has one for them, the attackers
    /// first. The camp squad doesn't stop for it: it is a race. Later on whoever is at home gets one.
    /// </summary>
    private void ArmSoldiers(List<BotUnit> attackers, List<BotUnit> guards, bool attacked)
    {
        var men = attackers.Concat(guards).ToDictionary(s => s.Id);
        foreach (var (id, crate) in _arming.ToList())
            if (attacked || !men.TryGetValue(id, out var man)
                || !(_turn.RocketCrates.Any(c => c.Id == crate) ? !man.HasRocket : !man.HasGrenade && _turn.GrenadeCrates.Any(c => c.Id == crate)))
                _arming.Remove(id);
        if (attacked)
            return;

        var first = _plan.RocketsAtHome ? guards : attackers;
        foreach (var crate in _turn.RocketCrates)
            for (int left = crate.Charges - _arming.Values.Count(id => id == crate.Id); left > 0; left--)
            {
                var taker = men.Values.Where(m => !m.HasRocket && !_arming.ContainsKey(m.Id) && !_returning.Contains(m.Id) && !_turretMen.Contains(m.Id)
                        && m.State is not (BotUnitState.Fighting or BotUnitState.Boarding) && m.Position.DistanceTo(crate.Position) < ARM_REACH)
                    // One without a grenade: he stays back, where it is of no use.
                    .OrderBy(m => !first.Contains(m)).ThenBy(m => !_jumpers.Contains(m.Id)).ThenBy(m => m.HasGrenade).ThenBy(m => m.Position.DistanceTo(crate.Position)).FirstOrDefault();
                if (taker == null)
                    break;
                _arming[taker.Id] = crate.Id;
            }

        foreach (var man in men.Values.OrderBy(m => !_jumpers.Contains(m.Id)).Where(m => !m.HasGrenade && !m.HasRocket && !_arming.ContainsKey(m.Id) && !_returning.Contains(m.Id)
                     && m.State is not (BotUnitState.Fighting or BotUnitState.Boarding)))
        {
            var crate = _turn.GrenadeCrates
                .Where(c => c.Position.DistanceTo(man.Position) < ARM_REACH && _arming.Values.Count(id => id == c.Id) < c.Charges)
                .MinBy(c => c.Position.DistanceTo(man.Position));
            if (crate != null)
                _arming[man.Id] = crate.Id;
        }

        foreach (var group in _arming.GroupBy(a => a.Value))
        {
            var told = group.Select(a => men[a.Key]).Where(m => m.State != BotUnitState.Fighting && IsNews(m, $"arm {group.Key}")).Select(m => m.Id).ToList();
            if (told.Count > 0)
                _orders.Add(new BotOrder { Kind = BotOrderKind.Arm, Units = told, Target = group.Key });
        }
    }

    /// <summary>
    /// Has guards put up the turret the army brought, and one of them man it, again when he has fallen.
    /// While the base is attacked nobody builds. Those at it are taken out of <paramref name="guards"/>.
    /// </summary>
    private void RaiseTurret(List<BotUnit> guards, BotBase home, bool attacked)
    {
        var turret = _turn.Turrets.Where(t => t.Position.DistanceTo(home.Position) < TURRET_AT_HOME).MaxBy(t => t.Progress);
        if (turret != null && _turn.Units.FirstOrDefault(u => u.Carrier == turret.Id) is { } gunner)
        {
            _turretMen.Clear();
            // Sent out with the last of them (SallyOut).
            if (!_guards.Contains(gunner.Id) && IsNews(gunner, "leave the turret"))
                _orders.Add(new BotOrder { Kind = BotOrderKind.Exit, Units = [turret.Id], Points = [_routes.Middle] });
            // He looks the other way, and from there he doesn't hold the flag: with nobody else to do it he goes.
            else if (home.CaptureProgress > 0f && guards.Count == 0 && IsNews(gunner, "save the flag"))
                _orders.Add(new BotOrder { Kind = BotOrderKind.Exit, Units = [turret.Id], Points = [home.Position] });
            return;
        }

        bool isUp = turret is { Progress: >= 1f };
        var crate = turret != null ? null : _turn.TurretCrates
            .Where(c => c.Position.DistanceTo(home.Position) < ARM_REACH && (c.Dragger == null || guards.Any(g => g.Id == c.Dragger)))
            .OrderBy(c => c.Dragger == null).ThenBy(c => c.Position.DistanceTo(home.Position)).FirstOrDefault();
        int wanted = isUp
            ? turret!.IsManned || home.CaptureProgress > 0f || IsEnemyNear(turret.Position, GUN_OVERRUN) ? 0 : 1
            : attacked || _turretSeconds > TURRET_SECONDS || (turret == null && crate == null) ? 0 : TURRET_BUILDERS;
        if (isUp)
            _turretSeconds = 0;
        else if (wanted > 0)
            _turretSeconds += _turn.Time - Math.Max(_lastTurn, _startedAt!.Value);

        var at = turret?.Position ?? crate?.Position ?? home.Position;
        var men = guards.Where(g => _turretMen.Contains(g.Id) || g.State != BotUnitState.Fighting)
            .OrderBy(g => g.Id != crate?.Dragger).ThenBy(g => !_turretMen.Contains(g.Id)).ThenBy(g => g.Position.DistanceTo(at))
            .Take(wanted).ToList();
        // The others back to their posts: Defend leaves alone who is busy.
        foreach (var man in guards.Where(g => _turretMen.Contains(g.Id) && !men.Contains(g) && g.State is BotUnitState.Busy or BotUnitState.Boarding))
            PatrolTo(man, home.Position, "leave the turret");
        _turretMen.Clear();
        _turretMen.UnionWith(men.Select(m => m.Id));
        guards.RemoveAll(men.Contains);
        men.RemoveAll(m => m.State is BotUnitState.Fighting or BotUnitState.Boarding);
        if (men.Count == 0)
            return;

        if (isUp)
        {
            if (IsNews(men[0], $"man {turret!.Id}"))
                _orders.Add(new BotOrder { Kind = BotOrderKind.Board, Units = [men[0].Id], Target = turret.Id });
        }
        else if (turret != null)
        {
            var told = men.Where(m => IsNews(m, $"build {turret.Id}")).Select(m => m.Id).ToList();
            if (told.Count > 0)
                _orders.Add(new BotOrder { Kind = BotOrderKind.Build, Units = told, Target = turret.Id });
        }
        else if (crate!.Dragger == null)
        {
            // One man pulls it; the other comes along once there is a place to build at.
            if (men.Count == _turretMen.Count && IsNews(men[0], $"pull {crate.Id}"))
                _orders.Add(new BotOrder { Kind = BotOrderKind.Board, Units = [men[0].Id], Target = crate.Id });
        }
        else if (men[0].Id == crate.Dragger && IsNews(men[0], $"place {crate.Id}"))
        {
            var front = Towards(home.Position, _routes.Middle);
            var spot = _routes.OpenNear(PointAt(home.Position, Math.Atan2(front.Y, front.X) + _turretAngle, _turretRadius));
            _orders.Add(new BotOrder { Kind = BotOrderKind.Build, Units = men.Select(m => m.Id).ToList(), Target = crate.Id, Points = [spot, _routes.Middle] });
        }
    }

    /// <summary>
    /// With the attack dead those at home wait: whoever beat it is on his way here. Once nobody has
    /// come for long enough they go out themselves, together and with the tank, all but one man; and
    /// after as long again he goes too, or two last guards would sit in their bases for ever.
    /// </summary>
    private void SallyOut(bool busy)
    {
        if (busy)
            _quietSince = _turn.Time;
        if (_turn.Time - _quietSince < (IsLate ? 0 : QUIET_SECONDS) || busy)
            return;
        _quietSince = _turn.Time;
        _tankStaysHome = false;
        // Down to the guns' crews: they are all that is left to go.
        if (_guards.Count == 0)
            foreach (var gun in _turn.Units.Where(u => u.Kind == BotUnitKind.Artillery && u.Passengers > 0))
                _orders.Add(new BotOrder { Kind = BotOrderKind.Exit, Units = [gun.Id], Points = [_routes.Middle] });
        // The one at the turret stays the longest; RaiseTurret gets him off it.
        ReleaseGuards(_guards.Count > 1 ? 1 : 0);
    }

    private void Recruit(List<BotUnit> squad)
    {
        if (_campDone)
            return;
        var camp = _camp!.Value;
        if (squad.Count == 0)
        {
            _campDone = true;
            return;
        }

        if (squad.Any(s => s.Position.DistanceTo(camp) < AT_BASE))
        {
            _atCampSince ??= _turn.Time;
            // Nobody there to be seen, for a while: taken, or dead.
            if (_turn.Villagers.Count > 0)
                _atCampSince = _turn.Time;
            else if (_turn.Time - _atCampSince > CAMP_WAIT_SECONDS)
            {
                _campDone = true;
                _campSquad.Clear();
                return;
            }
        }

        // One each: two at the same villager are no faster.
        var left = _turn.Villagers.Where(v => v.Position.DistanceTo(camp) < 40f).ToList();
        foreach (var soldier in squad)
        {
            if (soldier.Position.DistanceTo(camp) > 40f || _turn.Villagers.Count == 0)
            {
                HoldGround(soldier, camp, "camp");
                continue;
            }
            var villager = left.MinBy(v => v.Position.DistanceTo(soldier.Position));
            if (villager == null)
                continue;
            left.Remove(villager);
            if (soldier.Position.DistanceTo(villager.Position) > 2.5f || soldier.State == BotUnitState.Patrolling)
                GoTo(soldier, villager.Position, $"recruit {villager.Id}");
        }
    }

    /// <summary>
    /// Sends part of the attack home when enemies have got past it: as many men as got past but at
    /// most half, those nearest home first, and one tank - it is there in half the time, and with it
    /// on the base nobody can take it.
    /// </summary>
    private void SendBack(List<BotUnit> attackers, List<BotUnit> tanks, BotBase home, bool attacked)
    {
        _watch.Update(_turn, home, e => _still.TryGetValue(e.Id, out var still)
            && still.At.DistanceTo(e.Position) < STUCK_DISTANCE && _turn.Time - still.Since > HARMLESS_SECONDS);

        // Where the group was last turn; with nobody on foot attacking the tanks are all there is.
        var from = _group ?? (tanks.Count > 0 ? MiddleOf(tanks.Select(t => t.Position).ToList()) : (BotPoint?)null);
        var arrivals = from is { } group ? _watch.ArrivalsPast(_turn.Time, home.Position, group, CONTACT_RADIUS) : [];
        if (arrivals.Count == 0)
        {
            if (!attacked)
                _returning.Clear();
            return;
        }

        int already = attackers.Count(s => _returning.Contains(s.Id));
        int wanted = Math.Min(arrivals.Count, (attackers.Count + 1) / 2);
        double latest = arrivals.Min() + TOO_LATE_SECONDS;
        bool isInTime(BotUnit unit, float speed) => _turn.Time + unit.Position.DistanceTo(home.Position) / speed < latest;
        foreach (var soldier in attackers.Where(s => !_returning.Contains(s.Id) && isInTime(s, WALK_SPEED))
                     .OrderBy(s => s.Position.DistanceTo(home.Position)).Take(wanted - already))
            _returning.Add(soldier.Id);
        if (!tanks.Any(t => _returning.Contains(t.Id))
            && tanks.Where(t => isInTime(t, TANK_SPEED)).MinBy(t => t.Position.DistanceTo(home.Position)) is { } tank)
            _returning.Add(tank.Id);
    }

    /// <summary>
    /// Everyone at home, or on the way there, to a place of his own. Mostly that is an outpost: out of the
    /// capture zone, which anyone can shell without seeing it, and another one every so often. Only with the
    /// flag in danger do some of them, and the tanks, go into the zone, where one living man holds it.
    /// </summary>
    private void Defend(List<BotUnit> men, List<BotUnit> tanks, BotBase home)
    {
        // The bases are in the corners: whichever way they come, it is from about there.
        var front = Towards(home.Position, _routes.Middle);
        double ahead = Math.Atan2(front.Y, front.X);

        if (home.CaptureProgress > 0f || _turn.Enemies.Any(e => !e.IsFlying && IsFresh(e) && e.Position.DistanceTo(home.Position) < FLAG_ALARM))
            _flagAlarmUntil = _turn.Time + FLAG_ALARM_SECONDS;
        bool isFlagInDanger = _turn.Time < _flagAlarmUntil;
        var holders = !isFlagInDanger ? [] : men.OrderBy(m => !_posts.ContainsKey(m.Id)).ThenBy(m => m.Position.DistanceTo(home.Position))
            .Take(FLAG_HOLDERS).ToList();

        foreach (var id in _posts.Keys.Where(id => holders.All(m => m.Id != id)).ToList())
        {
            _posts.Remove(id);
            _facing.Remove(id);
        }
        foreach (var id in _outposts.Keys.Where(id => men.Concat(tanks).All(u => u.Id != id) || holders.Any(m => m.Id == id)).ToList())
        {
            _outposts.Remove(id);
            _facing.Remove(id);
        }

        foreach (var man in holders)
        {
            if (!_posts.TryGetValue(man.Id, out int post))
            {
                while (_posts.ContainsValue(post))
                    post++;
                _posts[man.Id] = post;
            }
            double angle = ahead + POST_ANGLES[post % POST_ANGLES.Length] * Math.PI / 180;
            // It is about to fall: in there at once, fight or not.
            if (home.CaptureProgress > FLAG_URGENT && man.Position.DistanceTo(home.Position) > POST_RADIUS)
                GoTo(man, PointAt(home.Position, angle, INNER_POST_RADIUS), "save the flag");
            else
                TakePost(man, PointAt(home.Position, angle, POST_RADIUS), angle, $"post {post}");
        }
        foreach (var man in men.Except(holders))
        {
            var outpost = OutpostOf(man, home, ahead);
            TakePost(man, outpost.Spot, outpost.Angle, $"outpost {outpost.Number}");
        }

        for (int i = 0; i < tanks.Count; i++)
        {
            if (IsWaitingForCrew(tanks[i]))
                continue;
            float across = (i - (tanks.Count - 1) / 2f) * INNER_POST_RADIUS;
            if (isFlagInDanger)
                StandAt(tanks[i], new BotPoint(home.Position.X - front.Y * across, home.Position.Y + front.X * across), "stand at the flag", TANK_SLACK);
            else
            {
                var outpost = OutpostOf(tanks[i], home, ahead);
                StandAt(tanks[i], outpost.Spot, $"outpost {outpost.Number}", TANK_SLACK);
            }
        }
    }

    /// <summary>
    /// Onto a post, looking away from the flag: each looks out his own way, or whoever comes from the side
    /// kills them unseen.
    /// </summary>
    private void TakePost(BotUnit man, BotPoint spot, double angle, string why)
    {
        var behind = PointAt(spot, angle, -POST_RUN_UP);
        if (man.State == BotUnitState.Fighting || man.Position.DistanceTo(spot) > 2 * POST_RUN_UP)
            // Turned to whoever he fought.
            _facing.Remove(man.Id);
        else if (man.Position.DistanceTo(behind) < 2f)
            _facing.Add(man.Id);
        bool isFacing = _facing.Contains(man.Id);
        StandAt(man, isFacing ? spot : behind, isFacing ? why : $"behind {why}", 1.5f);
    }

    /// <summary>
    /// Where this one keeps watch now. He gets another place when his time there is up, or at once when
    /// someone falls near it: whoever did that knows where to shoot.
    /// </summary>
    private Outpost OutpostOf(BotUnit unit, BotBase home, double ahead)
    {
        string id = unit.Id;
        if (_outposts.TryGetValue(id, out var now) && _turn.Time < now.Until
            && !_losses.Any(l => l.Time > now.Since && l.At.DistanceTo(now.Spot) < OUTPOST_LOSS_RADIUS))
            return now;

        // Away from the others, from where he was, and from where men have just died.
        var taken = _outposts.Values.Select(o => o.Spot).Concat(_losses.Select(l => l.At)).Concat(_turn.Turrets.Select(t => t.Position)).ToList();
        // Once out there he stays out: the way to the next one doesn't lead past the flag either.
        bool isOut = unit.Position.DistanceTo(home.Position) > OUTPOST_WAY;
        Outpost? best = null;
        float bestRoom = -1f;
        for (int i = 0; i < OUTPOST_TRIES; i++)
        {
            double angle = ahead + (_random.NextDouble() * 2 - 1) * OUTPOST_ARC * Math.PI / 180;
            var spot = _routes.OpenNear(PointAt(home.Position, angle, OUTPOST_MIN + (OUTPOST_MAX - OUTPOST_MIN) * _random.NextSingle()));
            // Far enough from everyone is enough: always the furthest would be the same few places.
            float room = spot.DistanceTo(home.Position) < OUTPOST_WAY || (isOut && DistanceToWay(home.Position, unit.Position, spot) < OUTPOST_WAY) ? 0f
                : Math.Min(OUTPOST_ROOM, taken.Select(t => t.DistanceTo(spot)).DefaultIfEmpty(OUTPOST_ROOM).Min());
            if (room <= bestRoom)
                continue;
            bestRoom = room;
            best = new Outpost(++_outpostCount, spot, angle, _turn.Time, _turn.Time + OUTPOST_SECONDS * (1 + _random.NextDouble()));
        }
        _facing.Remove(id);
        return _outposts[id] = best!;
    }

    /// <summary>How near the straight way from <paramref name="a"/> to <paramref name="b"/> comes to a point; not the endless line through them.</summary>
    private static float DistanceToWay(BotPoint p, BotPoint a, BotPoint b)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y, length = dx * dx + dy * dy;
        float along = length < 0.01f ? 0f : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / length, 0f, 1f);
        return p.DistanceTo(new BotPoint(a.X + dx * along, a.Y + dy * along));
    }

    private static BotPoint PointAt(BotPoint from, double angle, float distance) =>
        new(from.X + distance * (float)Math.Cos(angle), from.Y + distance * (float)Math.Sin(angle));

    /// <summary>Goes to a spot, fighting on the way, and stays on it.</summary>
    private void StandAt(BotUnit unit, BotPoint spot, string why, float slack)
    {
        float distance = unit.Position.DistanceTo(spot);
        if (distance < slack || unit.State is BotUnitState.Fighting or BotUnitState.Boarding or BotUnitState.Busy)
            return;
        // The way there would be gone round and round, so the last of it is an order of its own.
        bool near = distance < 2 * AT_BASE;
        if (IsNews(unit, near ? why : $"{why} far"))
            _orders.Add(new BotOrder { Kind = BotOrderKind.Patrol, Units = [unit.Id], Points = near ? [_routes.OpenNear(spot)] : _routes.Find(unit.Position, spot) });
    }

    /// <summary>Our heli in the air, or someone in it: no shell or tank does anything to him there.</summary>
    private bool IsOverhead(BotUnit unit) => _turn.Units.Any(h => h is { Kind: BotUnitKind.Heli, IsFlying: true } && (unit.Id == h.Id || unit.Carrier == h.Id));

    private bool IsAttacked(BotBase home) =>
        home.CaptureProgress > 0f
        // Whoever killed him may not have been seen.
        || _losses.Any(l => l.At.DistanceTo(home.Position) < 2 * ON_BASE)
        || _turn.Enemies.Any(e => IsFresh(e) && e.Position.DistanceTo(home.Position) < ALARM_RADIUS);

    /// <summary>An enemy base that can still be taken, mostly the nearest; the same one until it is or the attack is over.</summary>
    private int? PickTarget(BotBase home, List<BotUnit> attackers)
    {
        var open = Enumerable.Range(0, _turn.Bases.Count)
            .Where(i => _turn.Bases[i] is { IsMine: false, HasFallen: false } && !_deadBases.Contains(i))
            .OrderBy(i => _turn.Bases[i].Position.DistanceTo(home.Position)).ToList();
        if (_target is not { } index || !open.Contains(index))
        {
            _via = null;
            if (open.Count == 0)
            {
                _target = null;
                return null;
            }
            index = open[open.Count > 1 && !_plan.GoesNearest && _random.NextSingle() > NEAREST_CHANCE ? 1 : 0];
            _target = index;
        }

        var target = _turn.Bases[index];
        bool idle = target.CaptureProgress <= 0f && attackers.Any(s => s.Position.DistanceTo(target.Position) < AT_BASE);
        if (!idle)
            _waitingAt = null;
        else if (_waitingAt?.Base != index)
            _waitingAt = (index, _turn.Time);
        else if (_turn.Time - _waitingAt.Value.Since > DEAD_BASE_SECONDS)
        {
            _deadBases.Add(index);
            return PickTarget(home, attackers);
        }
        return index;
    }

    private void Hunt(List<BotUnit> soldiers, BotBase home)
    {
        foreach (var soldier in soldiers)
        {
            var enemy = _turn.Enemies.MinBy(e => e.Position.DistanceTo(soldier.Position));
            HoldGround(soldier, enemy?.Position ?? home.Position, enemy == null ? "home" : $"hunt {enemy.Id}");
        }
    }

    /// <summary>Goes to a place, fighting on the way, and walks round it once there.</summary>
    private void HoldGround(BotUnit soldier, BotPoint place, string why)
    {
        if (soldier.State is BotUnitState.Fighting or BotUnitState.Boarding or BotUnitState.Busy)
            return;

        bool there = soldier.Position.DistanceTo(place) < AT_BASE;
        // Until he strays well off it, he stays "there": the ring's edge isn't a line to dither on.
        if (!there && _memory[soldier.Id].Goal == $"{why} there" && soldier.Position.DistanceTo(place) < 2 * AT_BASE)
            there = true;
        if (!IsNews(soldier, there ? $"{why} there" : why))
            return;

        var points = there ? [] : _routes.Find(soldier.Position, place);
        if (points.Count > 0)
            points.RemoveAt(points.Count - 1);
        // His own way round: a bunch of men on one spot is what shells are for.
        double turn = _random.NextDouble() * Math.Tau;
        for (int i = 0; i < 3; i++)
        {
            double angle = turn + i * Math.Tau / 3;
            float radius = RING * (0.6f + 0.6f * _random.NextSingle());
            points.Add(_routes.OpenNear(new BotPoint(place.X + radius * (float)Math.Cos(angle), place.Y + radius * (float)Math.Sin(angle))));
        }
        _orders.Add(new BotOrder { Kind = BotOrderKind.Patrol, Units = [soldier.Id], Points = points });
    }

    #endregion

    private void GoTo(BotUnit unit, BotPoint to, string why)
    {
        // Following something that moves: again only once it is under way there or has stopped.
        if (IsNews(unit, why))
            _orders.Add(new BotOrder { Kind = BotOrderKind.Move, Units = [unit.Id], Points = _routes.Find(unit.Position, to) });
    }

    /// <summary>
    /// Goes there ready to fight on the way. A way of several points would be gone round again once
    /// there, so the reason has to change with time.
    /// </summary>
    private void PatrolTo(BotUnit unit, BotPoint to, string why)
    {
        if (IsNews(unit, why))
            _orders.Add(new BotOrder { Kind = BotOrderKind.Patrol, Units = [unit.Id], Points = _routes.Find(unit.Position, to) });
    }

    /// <summary>
    /// Whether to tell a unit this: it was told something else, has stopped short of it, or has got
    /// nowhere for a while. Notes that it was told.
    /// </summary>
    private bool IsNews(BotUnit unit, string goal)
    {
        var memory = _memory[unit.Id];
        if (memory.Goal == goal)
        {
            bool stopped = unit.State == BotUnitState.Idle && _turn.Time - memory.ToldAt > REPEAT_SECONDS;
            bool stuck = _turn.Time - memory.AtSince > STUCK_SECONDS;
            if (!stopped && !stuck)
                return false;
        }
        memory.Goal = goal;
        memory.ToldAt = _turn.Time;
        memory.At = unit.Position;
        memory.AtSince = _turn.Time;
        return true;
    }
}
