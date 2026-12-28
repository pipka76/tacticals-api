using tacticals_api_server.Domain.Bots;

namespace tacticals_bot_server.Brains;

/// <summary>
/// Plays by fixed rules. Soldiers crew the tanks and guns; a squad recruits the villagers, a few
/// guard the base, everyone else goes for the nearest enemy base and stands on it until it falls.
/// When the own base is attacked, those near enough come back.
///
/// The attackers go as one group (LeadGroup): in a spread line, a bound at a time, the tanks level
/// with them and the guns behind. Meeting enemies, the group stands and fights, closes in when it is
/// clearly stronger and falls back towards the guns when clearly weaker, by what the team knows.
///
/// Nobody fires on a Move order, so everything that may meet an enemy is a Patrol: soldiers and
/// tanks stop for whoever they meet and go on after. One with a single point ends standing there.
/// </summary>
public class RuleBrain : IBotBrain
{
    private const int CREW = 3;
    private const int CAMP_SQUAD = 3;
    private const int GUARDS = 3;
    /// <summary>A vehicle is only crewed while this many stay on foot: only they can take a base.</summary>
    private const int MIN_ON_FOOT = 4;
    private const float CREW_REACH = 150f;

    /// <summary>Within this of a base's flag they are there (the capture zone is 25 m).</summary>
    private const float AT_BASE = 20f;
    private const float RING = 14f;
    private const float ALARM_RADIUS = 120f;
    private const float RECALL_RADIUS = 350f;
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

    /// <summary>
    /// How far in front of the men the tanks go: a tank fires at 70 m, a soldier sees to 50, so from
    /// behind the men it would never get to shoot. And what hits a tank kills whoever is within 7 m.
    /// </summary>
    private const float TANK_LEAD = 20f;
    private const float TANK_SPACING = 40f;
    private const float TANK_SLACK = 12f;
    private const double TANK_REPEAT = 6;
    private const float GUN_BEHIND = 90f;
    private const float GUN_SLACK = 40f;
    private const float GUN_MIN_RANGE = 30f;
    private const float GUN_MAX_RANGE = 390f;
    /// <summary>No shell lands closer than this to anyone of ours: 10 m of blast and up to 12 m of scatter.</summary>
    private const float SHELL_SAFETY = 30f;
    private const double GUN_RELOAD_SECONDS = 16;
    private const float FRESH_SECONDS = 8f;

    private const double REPEAT_SECONDS = 8;
    private const double STUCK_SECONDS = 25;
    private const float STUCK_DISTANCE = 4f;

    /// <summary>What a unit was last told, so it isn't told again every turn.</summary>
    private class Memory
    {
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
    private readonly HashSet<string> _campSquad = new();
    private readonly HashSet<string> _guards = new();
    /// <summary>Enemy bases with nothing left to take, by index.</summary>
    private readonly HashSet<int> _deadBases = new();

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
        _camp = request.Camp;
        _campDone = _camp == null;

        // Each fills the army grid's 30 cells: a soldier 1, a tank or a gun 4.
        ArmySetup[] armies =
        [
            new() { SoldierCount = 18, TankCount = 2, ArtiCount = 1 },
            new() { SoldierCount = 22, TankCount = 1, ArtiCount = 1 },
            new() { SoldierCount = 22, TankCount = 2 },
        ];
        return armies[_random.Next(armies.Length)];
    }

    public List<BotOrder> Turn(BotTurnRequest turn)
    {
        _turn = turn;
        _orders = [];

        var home = turn.Bases.FirstOrDefault(b => b.IsMine);
        if (home == null)
            return _orders;

        Remember();
        var onFoot = turn.Units.Where(u => u.Kind == BotUnitKind.Soldier && u.State != BotUnitState.Inside).ToList();
        CrewVehicles(onFoot);
        var free = onFoot.Where(s => !_crews.ContainsKey(s.Id)).ToList();
        PickSquads(free, home);

        Recruit(free.Where(s => _campSquad.Contains(s.Id)).ToList());
        var guards = free.Where(s => _guards.Contains(s.Id)).ToList();
        var attackers = free.Where(s => !_campSquad.Contains(s.Id) && !_guards.Contains(s.Id)).ToList();

        if (IsAttacked(home))
        {
            var recalled = attackers.Where(s => s.Position.DistanceTo(home.Position) < RECALL_RADIUS).ToList();
            guards.AddRange(recalled);
            attackers = attackers.Except(recalled).ToList();
        }
        foreach (var guard in guards)
            HoldGround(guard, home.Position, "guard");

        var tanks = turn.Units.Where(u => u.Kind == BotUnitKind.Tank && u.Passengers > 0).ToList();
        var guns = turn.Units.Where(u => u.Kind == BotUnitKind.Artillery && u.Passengers >= CREW).ToList();
        var target = PickTarget(home, attackers);
        _group = null;
        if (target is { } index && attackers.Count > 0)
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
        foreach (var gun in guns)
            MoveGun(gun);
        FireGuns();
        _lastTurn = turn.Time;
        return _orders;
    }

    /// <summary>Forgets the dead, and notes who is getting anywhere.</summary>
    private void Remember()
    {
        var alive = _turn.Units.ToDictionary(u => u.Id);
        foreach (var id in _memory.Keys.Where(id => !alive.ContainsKey(id)).ToList())
            _memory.Remove(id);
        _campSquad.RemoveWhere(id => !alive.ContainsKey(id));
        _guards.RemoveWhere(id => !alive.ContainsKey(id));

        foreach (var unit in _turn.Units)
        {
            if (!_memory.TryGetValue(unit.Id, out var memory))
                _memory[unit.Id] = memory = new Memory { At = unit.Position, AtSince = _turn.Time };
            if (memory.At.DistanceTo(unit.Position) > STUCK_DISTANCE || unit.State is not (BotUnitState.Moving or BotUnitState.Patrolling))
            {
                memory.At = unit.Position;
                memory.AtSince = _turn.Time;
            }
        }
    }

    #region Vehicles

    private void CrewVehicles(List<BotUnit> onFoot)
    {
        var vehicles = _turn.Vehicles.Select(v => (v.Id, v.Kind, v.Position, Aboard: 0))
            .Concat(_turn.Units.Where(u => u.Kind != BotUnitKind.Soldier).Select(u => (u.Id, u.Kind, u.Position, Aboard: u.Passengers)))
            .Where(v => v.Kind is BotUnitKind.Tank or BotUnitKind.Artillery && v.Aboard < CREW)
            .ToList();

        // Off the list: those aboard, dead, or whose vehicle is full or gone.
        foreach (var (soldier, vehicle) in _crews.ToList())
            if (onFoot.All(s => s.Id != soldier) || vehicles.All(v => v.Id != vehicle))
                _crews.Remove(soldier);

        foreach (var vehicle in vehicles)
        {
            int coming = _crews.Values.Count(v => v == vehicle.Id);
            var nearest = onFoot.Where(s => !_crews.ContainsKey(s.Id) && s.Position.DistanceTo(vehicle.Position) < CREW_REACH)
                .OrderBy(s => s.Position.DistanceTo(vehicle.Position)).ToList();
            foreach (var soldier in nearest.Take(CREW - vehicle.Aboard - coming))
            {
                if (onFoot.Count - _crews.Count <= MIN_ON_FOOT)
                    break;
                _crews[soldier.Id] = vehicle.Id;
                _campSquad.Remove(soldier.Id);
                _guards.Remove(soldier.Id);
            }
        }

        foreach (var crew in _crews.GroupBy(c => c.Value))
        {
            var told = crew.Select(c => onFoot.First(s => s.Id == c.Key))
                .Where(s => s.State != BotUnitState.Boarding && IsNews(s, $"board {crew.Key}")).Select(s => s.Id).ToList();
            if (told.Count > 0)
                _orders.Add(new BotOrder { Kind = BotOrderKind.Board, Units = told, Target = crew.Key });
        }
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
                PatrolTo(tank, goal, $"alone {(int)(_turn.Time / 30)}");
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

    /// <summary>Behind the group and never past it; with nobody attacking the gun stays where it is.</summary>
    private void MoveGun(BotUnit gun)
    {
        if (_group is not { } group || gun.State == BotUnitState.Fighting || gun.Position.DistanceTo(group) < GUN_BEHIND + GUN_SLACK)
            return;
        // It can't fire on the move, and from here it reaches them.
        if (_turn.Enemies.Any(e => IsFresh(e) && InGunRange(gun, e.Position)))
            return;

        var way = Shorten(_routes.Find(gun.Position, group), gun.Position, GUN_BEHIND);
        if (way.Count > 0 && IsNews(gun, $"behind {(int)(group.X / GUN_SLACK)} {(int)(group.Y / GUN_SLACK)}"))
            _orders.Add(new BotOrder { Kind = BotOrderKind.Move, Units = [gun.Id], Points = way });
    }

    private static bool IsFresh(BotEnemy enemy) => enemy.InSight || enemy.Age < FRESH_SECONDS;

    private static bool InGunRange(BotUnit gun, BotPoint at) =>
        gun.Position.DistanceTo(at) is >= GUN_MIN_RANGE and <= GUN_MAX_RANGE;

    /// <summary>The Fire order is the whole team's: every gun in reach shells the one spot.</summary>
    private void FireGuns()
    {
        if (_turn.Time - _firedAt < GUN_RELOAD_SECONDS)
            return;
        var guns = _turn.Units.Where(u => u.Kind == BotUnitKind.Artillery && u.Passengers >= CREW).ToList();
        var known = _turn.Enemies.Where(IsFresh).ToList();
        var best = known
            .Where(e => guns.Any(g => InGunRange(g, e.Position)) && _turn.Units.All(u => u.Position.DistanceTo(e.Position) > SHELL_SAFETY))
            .OrderByDescending(e => (e.Kind == BotUnitKind.Soldier ? 1 : 4) + known.Count(o => o.Position.DistanceTo(e.Position) < 10f))
            .FirstOrDefault();
        if (best == null)
            return;

        _firedAt = _turn.Time;
        _orders.Add(new BotOrder { Kind = BotOrderKind.Fire, Points = [_routes.OpenNear(best.Position)] });
    }

    #endregion

    #region The group

    private void LeadGroup(List<BotUnit> attackers, List<BotUnit> tanks, List<BotUnit> guns, BotBase home, BotPoint goal, int index)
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
        if (middle.DistanceTo(goal) < (enemies.Count == 0 ? ASSAULT : ON_BASE))
        {
            _line = null;
            foreach (var soldier in men)
                HoldGround(soldier, goal, $"attack {index}");
            return;
        }

        var stance = PickStance(men, behind, tanks, enemies, middle);
        if (_line == null || NeedsNewLine(_line, stance, middle))
            _line = DrawLine(stance, men, enemies, guns, middle, home, goal);

        foreach (var soldier in men)
        {
            if (soldier.State is BotUnitState.Boarding or BotUnitState.Busy
                || (soldier.State == BotUnitState.Fighting && _line.Stance != Stance.FallBack))
                continue;
            // One who has only just come up takes a place in the next line.
            if (!_line.TryGetPlace(soldier.Id, out var place) || !IsNews(soldier, $"line {_line.Number}"))
                continue;
            _orders.Add(new BotOrder
            {
                Kind = _line.Stance == Stance.FallBack ? BotOrderKind.Move : BotOrderKind.Patrol,
                Units = [soldier.Id],
                Points = _line.Stance is Stance.March or Stance.FallBack ? _routes.Find(soldier.Position, place) : [place],
            });
        }
    }

    /// <summary>An empty vehicle looks like a manned one; only that nothing ever comes of it gives it away.</summary>
    private bool IsHarmless(BotEnemy vehicle, bool fighting)
    {
        if (_still.TryGetValue(vehicle.Id, out var still) && still.At.DistanceTo(vehicle.Position) < STUCK_DISTANCE)
        {
            // Once it is known to be empty, a fight with others doesn't make it dangerous.
            if (_turn.Time - still.Since > HARMLESS_SECONDS)
                return true;
            if (!fighting)
                return false;
        }
        _still[vehicle.Id] = (vehicle.Position, _turn.Time);
        return false;
    }

    private Stance PickStance(List<BotUnit> men, List<BotUnit> behind, List<BotUnit> tanks, List<BotEnemy> enemies, BotPoint middle)
    {
        if (enemies.Count == 0)
        {
            if (_gatherLeft <= 0 || behind.Count(b => b.Position.DistanceTo(middle) < GATHER_RADIUS) < 3)
                return Stance.March;
            _gatherLeft -= _turn.Time - _lastTurn;
            return Stance.Gather;
        }

        // No sooner than it can have made a difference.
        if (_line is { Stance: Stance.Hold or Stance.Press or Stance.FallBack } line && _turn.Time - line.Since < STANCE_SECONDS)
            return line.Stance;

        float ours = men.Count + TANK_WORTH * tanks.Count(t => t.Position.DistanceTo(middle) < GROUP_RADIUS);
        // A tank's commander in his hatch is seen as a soldier of his own.
        var vehicles = enemies.Where(e => e.Kind != BotUnitKind.Soldier).ToList();
        float theirs = TANK_WORTH * vehicles.Count
            + enemies.Count(e => e.Kind == BotUnitKind.Soldier && vehicles.All(v => v.Position.DistanceTo(e.Position) > 3f));
        if (ours >= theirs * PRESS_ODDS)
            return Stance.Press;
        if (ours < theirs * FALL_BACK_ODDS && _turn.Time - _fellBackAt > FALL_BACK_PAUSE)
            return Stance.FallBack;
        return Stance.Hold;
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
                to = Along(_routes.Find(middle, goal), middle, BOUND);
                facing = Towards(middle, to);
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
                foreach (var soldier in free.OrderBy(s => s.Position.DistanceTo(_camp!.Value)).Take(Math.Min(CAMP_SQUAD, free.Count / 3)))
                    _campSquad.Add(soldier.Id);
            foreach (var soldier in free.Where(s => !_campSquad.Contains(s.Id)).OrderBy(s => s.Position.DistanceTo(home.Position))
                         .Take(Math.Min(GUARDS, free.Count / 3)))
                _guards.Add(soldier.Id);
        }

        // Too few to spare anyone: everybody attacks but one guard.
        if (free.Count <= MIN_ON_FOOT)
            while (_guards.Count > 1)
                _guards.Remove(_guards.First());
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

    private bool IsAttacked(BotBase home) =>
        home.CaptureProgress > 0f
        || _turn.Enemies.Any(e => IsFresh(e) && e.Position.DistanceTo(home.Position) < ALARM_RADIUS);

    /// <summary>The nearest enemy base that can still be taken.</summary>
    private int? PickTarget(BotBase home, List<BotUnit> attackers)
    {
        int? best = null;
        for (int i = 0; i < _turn.Bases.Count; i++)
        {
            var b = _turn.Bases[i];
            if (b.IsMine || b.HasFallen || _deadBases.Contains(i))
                continue;
            if (best == null || b.Position.DistanceTo(home.Position) < _turn.Bases[best.Value].Position.DistanceTo(home.Position))
                best = i;
        }
        if (best is not { } index)
            return null;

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
