using tacticals_api_server.Domain.Bots;

namespace tacticals_bot_server.Brains;

/// <summary>
/// The airborne attack: a race. The enemy's army walks to our base as ours does to his, and a heli is four
/// times as fast. So everyone stays at home at first, then the helis take half of them to another side
/// of the enemy base, a turret crate with them, early enough to take it before he can take ours. They
/// come down out of reach of a turret at the flag, put their own up where it reaches the flag, and go in as
/// soon as it is manned, or it takes too long. The others hold our base.
///
/// There is one drop only. However it ends, nobody attacks again with the few men left: the gun the army brought,
/// which stands empty until then, goes POST_OUT towards the middle of the map, from where it reaches far more, the
/// men wait just ahead of it, all but the guards, and the helis look out for it (WaitAtPost). It changes its place after every
/// shot, since the enemy hears where it fired from, and comes nearer to one just out of its range (MovePostedGun).
/// Only late in the battle, and only with good odds (IsWorthAttacking), they go out once more by another strategy,
/// the guards staying; beaten, they come back to the gun.
/// </summary>
public partial class RuleBrain
{
    private const int SEATS = 6;
    /// <summary>So many at least stay, besides the guards; fewer than so many aren't worth a heli.</summary>
    private const int MIN_ON_FOOT_ATTACK = 3;
    private const int MIN_ABOARD = 3;
    /// <summary>The one with the crate has to fetch it first.</summary>
    private const double LOAD_SECONDS = 45;
    private const float HELI_SPEED = 10f;
    /// <summary>What it takes besides the flight: loading, coming down, putting up the turret, and taking the base.</summary>
    private const double STRIKE_SECONDS = 180;
    /// <summary>Not before those who bring something along have it.</summary>
    private const double FLY_FIRST = 25;
    /// <summary>With nowhere to land for so long, they walk.</summary>
    private const double NO_LANDING_SECONDS = 120;
    /// <summary>An enemy known this near home in the last so many seconds is on his way to it.</summary>
    private const float HOME_CLEAR = 250f;
    private const float HOME_CLEAR_SECONDS = 40f;
    /// <summary>They come down this far from the flag, out of reach of what may stand there (BASE_REACH); further off with no room nearer.</summary>
    private static readonly float[] LANDING_DISTANCES = [206f, 260f, 320f];
    /// <summary>Between two helis' drops.</summary>
    private const float LANDING_APART = 24f;
    /// <summary>This far round the base from where the others come is as good as right behind it.</summary>
    private const double LANDING_ANGLE = 100;
    /// <summary>
    /// Their turret stands this far from the flag: it reaches 80 m, and the defenders, up to 52 m out, see 50.
    /// </summary>
    private const float ASSAULT_TURRET = 72f;
    private const float ASSAULT_TURRET_SPOT = 30f;
    /// <summary>The others stand so far in front of it while it goes up.</summary>
    private const float SCREEN_LEAD = 8f;
    /// <summary>They wait no longer than this, from the landing on, and only so long with no turret to wait for.</summary>
    private const double ASSAULT_SECONDS = 150;
    private const double NO_TURRET_SECONDS = 20;
    /// <summary>Set down further from the base than this, they are an ordinary attack.</summary>
    private const float LANDED_NEAR = 350f;

    /// <summary>After the drop the gun stands this far from our flag, towards the middle of the map.</summary>
    private const float POST_OUT = 200f;
    /// <summary>The men wait this far ahead of it; one further than POST_REACH from there is on his way.</summary>
    private const float POST_AHEAD = 40f;
    private const float POST_REACH = 100f;
    /// <summary>It moves so far after a shot, but stays this near its post.</summary>
    private const float SHIFT = 32f;
    private const float SHIFT_LEASH = 65f;
    /// <summary>The shell is out by then; and the move is over by then.</summary>
    private const double SHOT_SECONDS = 2;
    private const double SHIFT_SECONDS = 15;
    /// <summary>An enemy so little out of range is worth going nearer to, at most so far from its post.</summary>
    private const float JUST_OUT = 90f;
    private const float REACH_LEASH = 130f;
    /// <summary>It goes so much nearer than it has to: he may be walking away.</summary>
    private const float REACH_SPARE = 20f;
    /// <summary>A heli looking out for it is so far ahead of it: what it sees from there the gun still reaches.</summary>
    private const float POST_LOOKOUT = 210f;
    /// <summary>So many besides the guards are enough for another attack once it is late.</summary>
    private const int BIG_ENOUGH = 8;

    private enum AssaultStage { Waiting, Loading, Flying, Landed, Posted, Over }

    private class Lift(string heli, List<string> men)
    {
        public readonly string Heli = heli;
        public readonly List<string> Men = men;
        /// <summary>The turret crate it takes along, and who brings it: the first of Men.</summary>
        public string? Crate;
        public bool IsDone;
    }

    private AssaultStage _assault = AssaultStage.Over;
    /// <summary>Those who fly, from the start until they have become ordinary attackers.</summary>
    private readonly HashSet<string> _jumpers = new();
    private readonly List<Lift> _lifts = [];
    private double _loadingSince;
    /// <summary>Since when there has been nowhere to land.</summary>
    private double? _noLandingSince;
    private double _landedAt;
    /// <summary>Where the gun belongs after the drop, and the last shot it has changed its place for.</summary>
    private BotPoint? _post;
    private double _shiftedFor = double.NegativeInfinity;
    private double _shiftedAt = double.NegativeInfinity;
    private int _assaultBase;
    private BotPoint? _landing;
    private BotPoint? _assaultTurret;
    /// <summary>The two at the turret: the same ones until it is manned, or the crate is left lying half way.</summary>
    private readonly HashSet<string> _assaultBuilders = new();
    private bool _strikes;
    private BattleLine? _screen;
    /// <summary>Where those who came down are.</summary>
    private BotPoint? _landed;

    /// <summary>In the helis, or about to be, or landed: led here, and by nobody else.</summary>
    private bool IsAssaulting => _assault is AssaultStage.Loading or AssaultStage.Flying or AssaultStage.Landed;

    /// <summary>At first every man is needed elsewhere: the gun stands empty until the first drop is decided.</summary>
    private bool DoesGunWait => _assault is not (AssaultStage.Over or AssaultStage.Posted);

    private void PickJumpers(List<BotUnit> free)
    {
        var army = _plan.Army;
        var men = free.Where(s => !_guards.Contains(s.Id) && !_campSquad.Contains(s.Id)).ToList();
        foreach (var man in men.Take(Math.Min(army.HeliCount * SEATS - army.TurretCrateCount, men.Count - MIN_ON_FOOT_ATTACK)))
            _jumpers.Add(man.Id);
    }

    /// <summary>One turn of it.</summary>
    private void Assault(BotBase home, bool attacked)
    {
        var alive = _turn.Units.Select(u => u.Id).ToHashSet();
        _jumpers.RemoveWhere(id => !alive.Contains(id));
        _landed = null;
        if (_assault == AssaultStage.Waiting)
            WaitToFly(home, attacked);
        if (_assault == AssaultStage.Loading)
            LoadLifts(home, attacked);
        if (_assault == AssaultStage.Flying)
            FlyLifts(home);
        if (_assault == AssaultStage.Landed)
            LeadJumpers();
        if (_assault == AssaultStage.Posted && IsLate && !attacked && IsWorthAttacking())
        {
            EndAssault();
            SwitchPlan();
        }

        // Nobody else looks after a turret away from home.
        if (_assault is AssaultStage.Over or AssaultStage.Posted)
            foreach (var gunner in _turn.Units.Where(u => u.Kind == BotUnitKind.Soldier && u.Carrier != null))
                if (_turn.Turrets.Find(t => t.Id == gunner.Carrier) is { } turret && turret.Position.DistanceTo(home.Position) > TURRET_AT_HOME
                    && IsNews(gunner, "leave the far turret"))
                    _orders.Add(new BotOrder { Kind = BotOrderKind.Exit, Units = [turret.Id], Points = [_routes.Middle] });
    }

    private void WaitToFly(BotBase home, bool attacked)
    {
        bool hasHeli = _turn.Vehicles.Any(v => v.Kind == BotUnitKind.Heli);
        // It may not be told of on the very first turn.
        if (IsLate || _jumpers.Count < MIN_ABOARD || (!hasHeli && _turn.Time - _startedAt > 5))
        {
            EndAssault();
            return;
        }
        if (!hasHeli || attacked || _target is not { } target || !IsTimeToFly(home))
            return;
        if (PickLanding(home.Position, home.Position, _turn.Bases[target].Position) != null)
            BeginLoading(home, target);
        // Turrets everywhere, and nobody has dealt with them: on foot, then.
        else if (_turn.Time - (_noLandingSince ??= _turn.Time) > NO_LANDING_SECONDS)
            EndAssault();
    }

    /// <summary>
    /// Whether those at the gun, the guards apart, would have a chance: enough of them, twice as many as all enemies
    /// known of, and neither a tank nor a manned turret about, which riflemen can do nothing against.
    /// </summary>
    private bool IsWorthAttacking()
    {
        int men = _turn.Units.Count(u => u.Kind == BotUnitKind.Soldier && u.State != BotUnitState.Inside && !_crews.ContainsKey(u.Id) && !_guards.Contains(u.Id));
        return men >= BIG_ENOUGH && _target is { } target && !_turn.Bases[target].HasFallen
            && men >= 2 * _turn.Enemies.Count(e => e.Kind == BotUnitKind.Soldier)
            && _nests.Count == 0 && _flak.All(f => f.Man != null || f.At.DistanceTo(_turn.Bases[target].Position) > BASE_REACH)
            && _turn.Enemies.All(e => e.Kind != BotUnitKind.Tank);
    }

    /// <summary>The drop is decided, one way or the other: from now on they wait with the gun.</summary>
    private void BeginPost()
    {
        _assault = AssaultStage.Posted;
        _jumpers.Clear();
        _lifts.Clear();
        _holds = true;
        _line = null;
        _shiftedFor = _firedAt;
    }

    private BotPoint PostOf(BotBase home)
    {
        if (_post is { } known)
            return known;
        var front = Towards(home.Position, _routes.Middle);
        float out_ = Math.Min(POST_OUT, home.Position.DistanceTo(_routes.Middle));
        var post = _routes.ClearingNear(new BotPoint(home.Position.X + front.X * out_, home.Position.Y + front.Y * out_), _routes.Middle);
        _post = post;
        return post;
    }

    /// <summary>Keeps the guards up to strength from those near home.</summary>
    private void FillGuards(List<BotUnit> free, BotBase home)
    {
        foreach (var man in free.Where(s => !_guards.Contains(s.Id) && s.Position.DistanceTo(home.Position) < RECALL_RADIUS)
                     .OrderBy(s => s.Position.DistanceTo(home.Position)).Take(_plan.Guards - _guards.Count).ToList())
            _guards.Add(man.Id);
    }

    /// <summary>Whoever is on foot and no guard waits ahead of the gun; those who come from the drop walk there each on his own.</summary>
    private void WaitAtPost(List<BotUnit> men, List<BotUnit> tanks, List<BotUnit> guns, BotBase home)
    {
        var post = PostOf(home);
        var front = Towards(home.Position, _routes.Middle);
        var spot = _routes.OpenNear(new BotPoint(post.X + front.X * POST_AHEAD, post.Y + front.Y * POST_AHEAD));
        var there = men.Where(m => m.Position.DistanceTo(spot) < POST_REACH).ToList();
        foreach (var man in men.Except(there))
            if (man.State != BotUnitState.Fighting)
                PatrolTo(man, spot, "to the gun");
        if (there.Count > 0)
            LeadGroup(there, tanks, guns, home, _routes.Middle, -1, spot);
        else
            _line = null;
    }

    /// <summary>
    /// After every shot to another place near its post; nearer to an enemy just out of range; else back to its post.
    /// </summary>
    private void MovePostedGun(BotUnit gun, BotBase home)
    {
        if (gun.State == BotUnitState.Fighting || IsEnemyNear(gun.Position, GUN_OVERRUN))
            return;
        var post = PostOf(home);
        var enemies = _turn.Enemies.Where(e => !e.IsFlying && IsFresh(e)).Select(e => (e.Id, e.Position))
            .Concat(_nests.Select(n => (n.Id, n.Position))).ToList();
        var inRange = enemies.Where(e => InGunRange(gun, e.Position)).Select(e => (BotPoint?)e.Position)
            .MinBy(p => p!.Value.DistanceTo(gun.Position));

        if (_firedAt > _shiftedFor)
        {
            if (_turn.Time - _firedAt < SHOT_SECONDS)
                return;
            _shiftedFor = _firedAt;
            if (ShiftFrom(gun.Position, post, inRange) is { } next && IsNews(gun, $"shift {_firedAt}"))
            {
                _shiftedAt = _turn.Time;
                _orders.Add(new BotOrder { Kind = BotOrderKind.Move, Units = [gun.Id], Points = _routes.Find(gun.Position, next, _gunTaste) });
                return;
            }
        }
        if (gun.State == BotUnitState.Moving && _turn.Time - _shiftedAt < SHIFT_SECONDS)
            return;

        if (inRange is { } target)
        {
            LeaveTrees(gun, target);
            return;
        }
        foreach (var (id, at) in enemies.Where(e => e.Position.DistanceTo(gun.Position) is > GUN_MAX_RANGE and < GUN_MAX_RANGE + JUST_OUT)
                     .OrderBy(e => e.Position.DistanceTo(gun.Position)))
        {
            var way = Towards(gun.Position, at);
            float ahead = gun.Position.DistanceTo(at) - GUN_MAX_RANGE + REACH_SPARE;
            var spot = _routes.ClearingNear(new BotPoint(gun.Position.X + way.X * ahead, gun.Position.Y + way.Y * ahead), at, GUN_MAX_RANGE);
            if (spot.DistanceTo(post) > REACH_LEASH || spot.DistanceTo(at) > GUN_MAX_RANGE)
                continue;
            if (IsNews(gun, $"reach {id}"))
                _orders.Add(new BotOrder { Kind = BotOrderKind.Move, Units = [gun.Id], Points = _routes.Find(gun.Position, spot, _gunTaste) });
            return;
        }
        if (gun.Position.DistanceTo(post) > SHIFT_LEASH && IsNews(gun, "to its post"))
            _orders.Add(new BotOrder { Kind = BotOrderKind.Move, Units = [gun.Id], Points = _routes.Find(gun.Position, post, _gunTaste) });
    }

    /// <summary>Another place near the post, from where it still reaches whom it was firing at.</summary>
    private BotPoint? ShiftFrom(BotPoint gun, BotPoint post, BotPoint? target)
    {
        float leash = Math.Max(SHIFT_LEASH, gun.DistanceTo(post));
        double start = _random.NextDouble() * Math.Tau;
        for (int i = 0; i < 12; i++)
        {
            var spot = PointAt(gun, start + i * Math.Tau / 12, SHIFT);
            if (OnMap(spot) != spot || spot.DistanceTo(post) > leash || _routes.OpenNear(spot).DistanceTo(spot) > 1f)
                continue;
            if (target is not { } at || (at.DistanceTo(spot) is >= GUN_MIN_RANGE and <= GUN_MAX_RANGE && _routes.CanShell(spot, at)))
                return spot;
        }
        return null;
    }

    private void EndAssault()
    {
        _assault = AssaultStage.Over;
        _jumpers.Clear();
        _lifts.Clear();
    }

    private bool IsTimeToFly(BotBase home)
    {
        if (_turn.Enemies.Any(e => !e.IsFlying && (e.InSight || e.Age < HOME_CLEAR_SECONDS) && e.Position.DistanceTo(home.Position) < HOME_CLEAR))
            return false;
        float walk = _turn.Bases.Where(b => !b.IsMine).Select(b => b.Position.DistanceTo(home.Position)).DefaultIfEmpty(0f).Min();
        return _turn.Time - _startedAt > Math.Max(FLY_FIRST, walk / WALK_SPEED - walk / HELI_SPEED - STRIKE_SECONDS);
    }

    private void BeginLoading(BotBase home, int target)
    {
        var men = _turn.Units.Where(u => _jumpers.Contains(u.Id) && u.State != BotUnitState.Inside).ToList();
        var crate = _turn.TurretCrates.Where(c => c.Dragger == null && c.Position.DistanceTo(home.Position) < ARM_REACH)
            .MinBy(c => c.Position.DistanceTo(home.Position));
        _jumpers.Clear();
        foreach (var heli in _turn.Vehicles.Where(v => v.Kind == BotUnitKind.Heli).OrderBy(v => v.Position.DistanceTo(home.Position)))
        {
            if (men.Count < MIN_ABOARD)
                break;
            // The first of them fetches the crate.
            var near = crate?.Position ?? heli.Position;
            var crew = men.OrderBy(m => m.Position.DistanceTo(near)).Take(crate == null ? SEATS : SEATS - 1).Select(m => m.Id).ToList();
            _lifts.Add(new Lift(heli.Id, crew) { Crate = crate?.Id });
            crate = null;
            men.RemoveAll(m => crew.Contains(m.Id));
            foreach (var id in crew)
            {
                _jumpers.Add(id);
                _arming.Remove(id);
            }
        }
        (_assault, _assaultBase, _loadingSince) = (AssaultStage.Loading, target, _turn.Time);
    }

    private void LoadLifts(BotBase home, bool attacked)
    {
        // On the ground they are all in one place, and can't shoot back.
        if (attacked)
        {
            foreach (var lift in _lifts.Where(l => _turn.Units.Any(u => u.Id == l.Heli)))
                _orders.Add(new BotOrder { Kind = BotOrderKind.Exit, Units = [lift.Heli], Points = [home.Position] });
            _lifts.Clear();
            _assault = AssaultStage.Waiting;
            return;
        }
        bool isLate = _turn.Time - _loadingSince > LOAD_SECONDS;
        bool isLoaded = true;
        foreach (var lift in _lifts)
        {
            var outside = _turn.Units.Where(u => lift.Men.Contains(u.Id) && u.Carrier != lift.Heli).ToList();
            if (outside.Count > 0 && !isLate)
            {
                isLoaded = false;
                foreach (var man in outside.Where(m => m.State != BotUnitState.Boarding))
                {
                    // Once it is in the hold it isn't told of any more.
                    bool fetches = man.Id == lift.Men[0] && _turn.TurretCrates.Find(c => c.Id == lift.Crate) is { } crate && crate.Dragger != man.Id;
                    var into = fetches ? lift.Crate! : lift.Heli;
                    if (IsNews(man, $"board {into}"))
                        _orders.Add(new BotOrder { Kind = BotOrderKind.Board, Units = [man.Id], Target = into });
                }
                continue;
            }
            // The rest go on foot.
            foreach (var man in outside)
            {
                PatrolTo(man, home.Position, "leave the heli");
                _jumpers.Remove(man.Id);
                lift.Men.Remove(man.Id);
            }
        }
        if (isLoaded)
            _assault = AssaultStage.Flying;
    }

    private void FlyLifts(BotBase home)
    {
        var goal = _turn.Bases[_assaultBase].Position;
        for (int i = 0; i < _lifts.Count; i++)
        {
            var lift = _lifts[i];
            if (lift.IsDone)
                continue;
            var aboard = _turn.Units.Where(u => u.Carrier == lift.Heli).ToList();
            if (_turn.Units.Find(u => u.Id == lift.Heli) is not { } heli || aboard.Count <= 1)
            {
                // They are out, or it is down. The one still in it is its pilot from now on.
                lift.IsDone = true;
                _jumpers.ExceptWith(aboard.Select(u => u.Id));
                continue;
            }
            var spot = PickLanding(heli.Position, home.Position, goal);
            if (spot is { } landing)
            {
                var side = Towards(goal, landing);
                float across = (i - (_lifts.Count - 1) / 2f) * LANDING_APART;
                spot = _routes.OpenNear(new BotPoint(landing.X - side.Y * across, landing.Y + side.X * across));
            }
            DropAt(heli, spot, home, mindsBases: true);
        }
        if (_lifts.All(l => l.IsDone))
            (_assault, _landedAt) = (AssaultStage.Landed, _turn.Time);
    }

    /// <summary>Where they come down: as far round the enemy base from the others' way as there is room for, the same place while it is safe.</summary>
    private BotPoint? PickLanding(BotPoint heli, BotPoint home, BotPoint goal)
    {
        bool isSafe(BotPoint p) => !_turn.Enemies.Any(e => !e.IsFlying && (e.InSight || e.Age < GUESS_SECONDS) && e.Position.DistanceTo(p) < DROP_CLEAR)
            // Each heli goes a little to one side of it.
            && _flak.All(f => f.At.DistanceTo(p) > f.Reach + LANDING_APART)
            && FlyWay(heli, p, mindsBases: true) != null;

        if (_landing is { } chosen && isSafe(chosen))
            return chosen;
        _landing = null;
        var from = Towards(goal, _group ?? home);
        double ahead = Math.Atan2(from.Y, from.X);
        foreach (float distance in LANDING_DISTANCES)
        {
            double best = double.NegativeInfinity;
            for (int degrees = -180; degrees < 180; degrees += 10)
            {
                var spot = PointAt(goal, ahead + degrees * Math.PI / 180, distance);
                double score = Math.Min(Math.Abs(degrees), LANDING_ANGLE) + 20 * _random.NextDouble();
                if (score <= best || OnMap(spot) != spot || _routes.OpenNear(spot).DistanceTo(spot) > LANDING_APART / 2 || !isSafe(spot))
                    continue;
                best = score;
                _landing = spot;
            }
            if (_landing != null)
                break;
        }
        return _landing;
    }

    private void LeadJumpers()
    {
        var goal = _turn.Bases[_assaultBase];
        var men = _turn.Units.Where(u => _jumpers.Contains(u.Id) && u.State != BotUnitState.Inside).ToList();
        var turret = _assaultTurret is { } at ? _turn.Turrets.Where(t => t.Position.DistanceTo(at) < ASSAULT_TURRET_SPOT).MaxBy(t => t.Progress) : null;
        var gunner = turret == null ? null : _turn.Units.Find(u => u.Carrier == turret.Id);
        // Nobody left to go in: the gunner alone takes no base.
        if (goal.HasFallen || _deadBases.Contains(_assaultBase) || men.Count == 0)
        {
            BeginPost();
            return;
        }
        var middle = MiddleOf(men.Select(m => m.Position).ToList());
        if (middle.DistanceTo(goal.Position) > LANDED_NEAR)
        {
            // Dropped at home again, with nowhere to land.
            EndAssault();
            return;
        }
        _landed = middle;

        double since = _turn.Time - _landedAt;
        var crate = turret != null ? null : _turn.TurretCrates
            .Where(c => c.Position.DistanceTo(middle) < ARM_REACH && (c.Dragger == null || men.Any(m => m.Id == c.Dragger)))
            .MinBy(c => c.Position.DistanceTo(middle));
        if (turret == null && _nests.Any(n => _assaultTurret is { } spot && n.Position.DistanceTo(spot) < NEST_REACH))
            _assaultTurret = null;
        _assaultTurret ??= PickAssaultTurret(goal.Position, middle);
        // Crates under a parachute aren't told of, so there may be one yet.
        bool hasTurret = _assaultTurret != null && (crate != null || turret != null || since < NO_TURRET_SECONDS);
        _strikes |= gunner != null || !hasTurret || since > ASSAULT_SECONDS
            || (_group is { } others && others.DistanceTo(goal.Position) < ASSAULT);

        if (hasTurret && gunner == null && since < ASSAULT_SECONDS && turret?.IsManned != true)
            BuildAssaultTurret(men, crate, turret, goal.Position);

        if (_strikes)
        {
            foreach (var man in men)
                HoldGround(man, goal.Position, $"attack {_assaultBase}");
            return;
        }
        var spotAt = _assaultTurret!.Value;
        var facing = Towards(spotAt, goal.Position);
        _screen ??= new BattleLine(Stance.Hold, ++_lines, _turn.Time,
            new BotPoint(spotAt.X + facing.X * SCREEN_LEAD, spotAt.Y + facing.Y * SCREEN_LEAD), facing, men, _routes.OpenNear);
        foreach (var man in men)
            if (_screen.TryGetPlace(man.Id, out var place))
                StandAt(man, place, "screen", 3f);
    }

    private BotPoint? PickAssaultTurret(BotPoint goal, BotPoint from)
    {
        var side = Towards(goal, from);
        double angle = Math.Atan2(side.Y, side.X);
        foreach (int degrees in new[] { 0, 20, -20, 40, -40 })
        {
            var spot = _routes.OpenNear(PointAt(goal, angle + degrees * Math.PI / 180, ASSAULT_TURRET));
            if (spot.DistanceTo(goal) is > ASSAULT_TURRET - 10f and < ASSAULT_TURRET + 6f && _nests.All(n => n.Position.DistanceTo(spot) > NEST_REACH))
                return spot;
        }
        return null;
    }

    /// <summary>Two of them pull the crate up, build it, and one gets on. They are taken out of <paramref name="men"/>.</summary>
    private void BuildAssaultTurret(List<BotUnit> men, BotTurretCrate? crate, BotTurret? turret, BotPoint goal)
    {
        bool isUp = turret is { Progress: >= 1f };
        if ((turret?.Position ?? crate?.Position) is not { } at)
            return;
        var builders = men.OrderBy(m => m.Id != crate?.Dragger).ThenBy(m => !_assaultBuilders.Contains(m.Id)).ThenBy(m => m.Position.DistanceTo(at)).Take(isUp ? 1 : TURRET_BUILDERS).ToList();
        _assaultBuilders.Clear();
        _assaultBuilders.UnionWith(builders.Select(b => b.Id));
        men.RemoveAll(builders.Contains);
        foreach (var man in builders.Where(b => b.State is not (BotUnitState.Fighting or BotUnitState.Boarding)))
        {
            if (isUp)
            {
                if (IsNews(man, $"man {turret!.Id}"))
                    _orders.Add(new BotOrder { Kind = BotOrderKind.Board, Units = [man.Id], Target = turret.Id });
            }
            else if (turret != null)
            {
                if (IsNews(man, $"build {turret.Id}"))
                    _orders.Add(new BotOrder { Kind = BotOrderKind.Build, Units = [man.Id], Target = turret.Id });
            }
            else if (crate!.Dragger == null)
            {
                if (man == builders[0] && IsNews(man, $"pull {crate.Id}"))
                    _orders.Add(new BotOrder { Kind = BotOrderKind.Board, Units = [man.Id], Target = crate.Id });
            }
            else if (man.Id == crate.Dragger && IsNews(man, $"place {crate.Id}"))
                _orders.Add(new BotOrder { Kind = BotOrderKind.Build, Units = builders.Select(b => b.Id).ToList(), Target = crate.Id, Points = [_assaultTurret!.Value, goal] });
        }
    }
}
