using tacticals_api_server.Domain.Bots;

namespace tacticals_bot_server.Brains;

/// <summary>
/// Plays by fixed rules. Soldiers crew the tanks and guns; a squad recruits the villagers, a few
/// guard the base, everyone else goes for the nearest enemy base and stands on it until it falls,
/// the tanks along with them and the guns behind, shelling what anyone sees. When the own base is
/// attacked, those near enough come back.
///
/// Soldiers on a Move order don't fire, so on foot everything is a Patrol: they fight whoever they
/// meet and walk on. Tanks can't patrol; they are stopped when there is something to shoot at.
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
    private const float RING = 10f;
    private const float ALARM_RADIUS = 120f;
    private const float RECALL_RADIUS = 350f;
    /// <summary>On a base for so long and nothing happens: its team is out already.</summary>
    private const double DEAD_BASE_SECONDS = 60;
    private const double CAMP_WAIT_SECONDS = 20;

    private const float TANK_RANGE = 70f;
    private const float TANK_ESCORT = 25f;
    private const float GUN_MIN_RANGE = 30f;
    private const float GUN_MAX_RANGE = 390f;
    private const float GUN_STAND_OFF = 250f;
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

        var target = PickTarget(home, attackers);
        if (target is { } index)
            foreach (var soldier in attackers)
                HoldGround(soldier, turn.Bases[index].Position, $"attack {index}");
        else
            // Nothing left to take: what is left of the enemies is somewhere out there.
            Hunt(attackers, home);

        var goal = target is { } t ? turn.Bases[t].Position : home.Position;
        foreach (var tank in turn.Units.Where(u => u.Kind == BotUnitKind.Tank))
            DriveTank(tank, attackers, goal, target != null);
        foreach (var gun in turn.Units.Where(u => u.Kind == BotUnitKind.Artillery && u.Passengers >= CREW))
            MoveGun(gun, home, goal, target != null);
        FireGuns();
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

    private void DriveTank(BotUnit tank, List<BotUnit> attackers, BotPoint goal, bool attacking)
    {
        if (IsWaitingForCrew(tank) || tank.State == BotUnitState.Fighting)
            return;

        // It only shoots standing still; idle, it finds its targets itself.
        if (_turn.Enemies.Any(e => e.InSight && e.Position.DistanceTo(tank.Position) < TANK_RANGE))
        {
            if (tank.State == BotUnitState.Moving && IsNews(tank, "halt"))
                _orders.Add(new BotOrder { Kind = BotOrderKind.Move, Units = [tank.Id], Points = [tank.Position] });
            return;
        }

        // Nobody on foot is left to take the base: the crew does it.
        if (attacking && attackers.Count == 0 && tank.Position.DistanceTo(goal) < AT_BASE)
        {
            if (IsNews(tank, "get out"))
                _orders.Add(new BotOrder { Kind = BotOrderKind.Exit, Units = [tank.Id], Points = [goal] });
            return;
        }

        // Twice as fast as those on foot: along with them rather than ahead alone.
        var to = goal;
        if (attackers.Count > 0)
        {
            var lead = attackers.OrderBy(s => s.Position.DistanceTo(goal)).ElementAt(attackers.Count / 2).Position;
            to = lead;
        }
        if (tank.Position.DistanceTo(to) > TANK_ESCORT)
            GoTo(tank, to, "escort");
    }

    private void MoveGun(BotUnit gun, BotBase home, BotPoint goal, bool attacking)
    {
        if (!attacking || gun.State == BotUnitState.Fighting || gun.Position.DistanceTo(goal) <= GUN_STAND_OFF)
            return;
        // Not into a fight with only its crew.
        if (_turn.Enemies.Any(e => (e.InSight || e.Age < FRESH_SECONDS) && InGunRange(gun, e.Position)))
            return;

        var way = _routes.Find(gun.Position, goal);
        int last = Math.Max(way.FindIndex(p => p.DistanceTo(goal) < GUN_STAND_OFF), 0);
        // A leg can be long: stop on it as soon as the gun is near enough.
        var from = last == 0 ? gun.Position : way[last - 1];
        var stop = way[last];
        for (float share = 0.05f; share < 1f; share += 0.05f)
        {
            var at = new BotPoint(from.X + (way[last].X - from.X) * share, from.Y + (way[last].Y - from.Y) * share);
            if (at.DistanceTo(goal) >= GUN_STAND_OFF)
                continue;
            stop = at;
            break;
        }
        way = [.. way.Take(last), _routes.OpenNear(stop)];
        if (gun.Position.DistanceTo(way[^1]) > 10f && IsNews(gun, $"support {goal}"))
            _orders.Add(new BotOrder { Kind = BotOrderKind.Move, Units = [gun.Id], Points = way });
    }

    private static bool InGunRange(BotUnit gun, BotPoint at) =>
        gun.Position.DistanceTo(at) is >= GUN_MIN_RANGE and <= GUN_MAX_RANGE;

    /// <summary>The Fire order is the whole team's: every gun in reach shells the one spot.</summary>
    private void FireGuns()
    {
        if (_turn.Time - _firedAt < GUN_RELOAD_SECONDS)
            return;
        var guns = _turn.Units.Where(u => u.Kind == BotUnitKind.Artillery && u.Passengers >= CREW).ToList();
        var known = _turn.Enemies.Where(e => e.InSight || e.Age < FRESH_SECONDS).ToList();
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
        || _turn.Enemies.Any(e => (e.InSight || e.Age < FRESH_SECONDS) && e.Position.DistanceTo(home.Position) < ALARM_RADIUS);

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
