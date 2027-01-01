using tacticals_api_server.Domain.Bots;

namespace tacticals_bot_server.Brains;

/// <summary>
/// The heli, for an army that has one. First it races men to the villagers' camp and drops them just
/// short of it (Airlift). From then on, with only its pilot, it is the team's eyes (Scout): it hovers
/// ahead of the attackers, or over the base when that is attacked or nobody is out, looking the way
/// the enemy is; what it sees the guns can shell. Turrets and rockets reach it up there, so it keeps out of
/// the range of every one the team has seen or heard, on its way too (FlyWay). A second one watches over the base.
/// It sees only ahead of it, so where it has nobody to go along with it doesn't stay in one place either, but
/// looks about from one after another (Roam).
/// </summary>
public partial class RuleBrain
{
    private const int JUMPERS = 5;
    /// <summary>Whoever isn't aboard by then walks.</summary>
    private const double BOARD_SECONDS = 25;
    private const double BOARD_GIVE_UP_SECONDS = 60;
    /// <summary>They come down so far from the camp, on our side of it; further off with an enemy near there.</summary>
    private static readonly float[] DROP_SHORT = [25f, 60f, 100f, 140f];
    /// <summary>Under a parachute they can't shoot back: never this near an enemy we know of.</summary>
    private const float DROP_CLEAR = 70f;
    /// <summary>It keeps a little further off a turret than that fires.</summary>
    private const float FLAK_REACH = TURRET_RANGE + 20f;
    /// <summary>
    /// A rocket is fired from up to 120 m, and is there within three seconds: too fast to get out of the way of
    /// with one order a second, so all that helps is to stay out of reach. He goes on walking meanwhile.
    /// </summary>
    private const float ROCKET_REACH = 140f;
    /// <summary>So long after he was last seen with it, or fired it, he is taken to be about there.</summary>
    private const double ROCKET_SECONDS = 60;
    /// <summary>One we have only heard is taken to be there for so long.</summary>
    private const double FLAK_SECONDS = 240;
    /// <summary>
    /// An enemy base mostly has one we don't know of yet, up to 42 m off its flag. It is kept off that
    /// too, until our men are this near the base without having heard any.
    /// </summary>
    private const float BASE_REACH = TURRET_RANGE + TURRET_MAX + 8f;
    private const float BASE_CHECKED = 100f;
    /// <summary>Rifles reach a heli within about 30 m across the ground.</summary>
    private const float RIFLES_CLEAR = 100f;
    /// <summary>It sees 150 m, 75° to either side of its nose: this far ahead of the group it sees well past whoever they can meet.</summary>
    private const float SCOUT_LEAD = 60f;
    private const float SCOUT_BACK = 120f;
    /// <summary>It moves on once it would be better off by this much.</summary>
    private const float SCOUT_SLACK = 30f;
    /// <summary>It goes on looking the way it flew, so it comes to its place from this far behind.</summary>
    private const float SCOUT_RUN_UP = 20f;
    /// <summary>A pilot is only spared with so many others on foot, and with fewer than so many left he gets out to fight.</summary>
    private const int PILOT_SPARE = 7;
    private const int PILOT_LEAVES = 3;
    private const float MAP_EDGE = 5f;
    private const float FLAK_MOVED = 40f;
    private const double CAMP_WAIT_FOR_LIFT = 150;

    private enum AirliftStage { Waiting, Boarding, Flying, Over }

    private AirliftStage _airlift = AirliftStage.Over;
    private bool _wasAirlift;
    private double _boardingSince;
    /// <summary>Those told to get into the heli, until they are out again or it flies as our scout.</summary>
    private readonly HashSet<string> _riders = new();
    private BotPoint? _drop;
    /// <summary>What would shoot it down up to Reach: a turret, or Man with a rocket; and when it was last known to be there.</summary>
    private readonly record struct Flak(BotPoint At, double Time, float Reach, string? Man = null);
    private readonly List<Flak> _flak = new();
    /// <summary>Where each heli hovers.</summary>
    private readonly Dictionary<string, BotPoint> _stations = new();
    /// <summary>Each heli's last order, what it had to keep away from, where it leads, and when it was given.</summary>
    private readonly Dictionary<string, (string Goal, string Flak, BotPoint To, double At)> _heliTold = new();
    /// <summary>It looks out from one place for so long, then from another at least so many degrees further round, up to so many off the front.</summary>
    private const double ROAM_LOOK_SECONDS = 8;
    private const int ROAM_TURN = 30;
    private const int ROAM_ARC = 75;
    /// <summary>It is there in less than this, or something keeps it from getting there.</summary>
    private const double ROAM_SECONDS = 60;
    private const float ROAM_THERE = 10f;
    private const int ROAM_TRIES = 6;
    /// <summary>Roaming about the base or those who came down with it, it goes this far out.</summary>
    private const float ROAM_LEAD = 110f;
    /// <summary>Where each heli looks out from now: degrees off the front, since when, and since when it has been there.</summary>
    private readonly Dictionary<string, (int Degrees, double Since, double? ThereSince)> _roams = new();
    /// <summary>Between two helis over the same place.</summary>
    private const float SCOUT_APART = 50f;

    private BotUnit? OurHeli => _turn.Units.FirstOrDefault(u => u.Kind == BotUnitKind.Heli);

    /// <summary>Whether the camp has to wait: its squad is in the heli, or about to be.</summary>
    private bool IsAirlifting => _airlift != AirliftStage.Over;

    /// <summary>Men are being flown to the camp or are recruiting there; the attack waits for them, but not for ever.</summary>
    private bool IsCampFlownTo => _wasAirlift && !_campDone && _turn.Time - _startedAt < CAMP_WAIT_FOR_LIFT;

    /// <summary>Remembers the turrets that reach aircraft, also those not heard for a while.</summary>
    private void WatchFlak()
    {
        foreach (var nest in _nests)
        {
            _flak.RemoveAll(f => f.Man == null && f.At.DistanceTo(nest.Position) < GUNNER_SPOT);
            _flak.Add(new Flak(nest.Position, _turn.Time, FLAK_REACH));
        }
        foreach (var enemy in _turn.Enemies.Where(e => e.HasRocket))
        {
            _flak.RemoveAll(f => f.Man == enemy.Id);
            _flak.Add(new Flak(enemy.Position, _turn.Time, ROCKET_REACH, enemy.Id));
        }
        _flak.RemoveAll(f => _turn.Time - f.Time > (f.Man == null ? FLAK_SECONDS : ROCKET_SECONDS)
            || f.Man == null && _turn.Turrets.Any(t => !t.IsManned && t.Position.DistanceTo(f.At) < GUNNER_SPOT));
    }

    /// <summary>Gets men into the heli and drops them at the camp. Later on only finds it a new pilot.</summary>
    private void Airlift(List<BotUnit> free, BotBase home)
    {
        var alive = _turn.Units.Select(u => u.Id).ToHashSet();
        _riders.RemoveWhere(id => !alive.Contains(id));

        var parked = _turn.Vehicles.Where(v => v.Kind == BotUnitKind.Heli).MinBy(v => v.Position.DistanceTo(home.Position));
        if (_airlift == AirliftStage.Waiting)
        {
            if (parked == null || _campDone || _turn.Time - _startedAt > BOARD_SECONDS)
            {
                // It may not be told of on the very first turn.
                if (_campDone || _turn.Time - _startedAt > 5)
                    _airlift = AirliftStage.Over;
                return;
            }
            // Half of those who are free at most: the base needs its guards.
            _campSquad.Clear();
            var men = free.Where(s => !_guards.Contains(s.Id)).OrderBy(s => s.Position.DistanceTo(parked.Position))
                .Take(Math.Min(1 + JUMPERS, free.Count / 2)).ToList();
            foreach (var man in men)
            {
                _riders.Add(man.Id);
                _campSquad.Add(man.Id);
                _arming.Remove(man.Id);
            }
            free.RemoveAll(men.Contains);
            _boardingSince = _turn.Time;
            _airlift = AirliftStage.Boarding;
            _wasAirlift = true;
        }
        else if (_airlift == AirliftStage.Over && _assault == AssaultStage.Over && OurHeli == null && parked != null && _riders.Count == 0
            && free.Count >= PILOT_SPARE && !IsEnemyNear(parked.Position, GUN_CLEAR)
            && free.Where(s => s.State != BotUnitState.Fighting && s.Position.DistanceTo(parked.Position) < ARM_REACH)
                .MinBy(s => s.Position.DistanceTo(parked.Position)) is { } pilot)
        {
            _riders.Add(pilot.Id);
            _campSquad.Remove(pilot.Id);
            _guards.Remove(pilot.Id);
            _arming.Remove(pilot.Id);
            free.Remove(pilot);
            _boardingSince = _turn.Time;
        }

        var heli = OurHeli;
        var aboard = heli == null ? [] : _turn.Units.Where(u => u.Carrier == heli.Id).ToList();
        if (_airlift is AirliftStage.Boarding or AirliftStage.Over && _riders.Count > 0)
        {
            double waited = _turn.Time - _boardingSince;
            var outside = _turn.Units.Where(u => _riders.Contains(u.Id) && u.State != BotUnitState.Inside).ToList();
            if (outside.Count > 0 && waited < (aboard.Count > 0 ? BOARD_SECONDS : BOARD_GIVE_UP_SECONDS))
            {
                if ((heli?.Id ?? parked?.Id) is { } target)
                {
                    var told = outside.Where(s => s.State != BotUnitState.Boarding && IsNews(s, $"board {target}")).Select(s => s.Id).ToList();
                    if (told.Count > 0)
                        _orders.Add(new BotOrder { Kind = BotOrderKind.Board, Units = told, Target = target });
                }
                return;
            }
            // The rest go on foot.
            foreach (var man in outside)
                PatrolTo(man, home.Position, "leave the heli");
            _riders.ExceptWith(outside.Select(s => s.Id));
            if (_airlift == AirliftStage.Boarding)
                _airlift = aboard.Count > 0 ? AirliftStage.Flying : AirliftStage.Over;
            else
                _riders.Clear();
        }

        if (_airlift != AirliftStage.Flying)
            return;
        if (heli == null || aboard.Count <= 1)
        {
            // They are out, or it is down. The one still in it is its pilot from now on.
            _campSquad.ExceptWith(aboard.Select(u => u.Id));
            _riders.Clear();
            _airlift = AirliftStage.Over;
            return;
        }
        DropAt(heli, PickDrop(heli, home), home);
    }

    /// <summary>Just short of the camp, the same place until an enemy or a turret turns up there; null with none that is safe.</summary>
    private BotPoint? PickDrop(BotUnit heli, BotBase home)
    {
        bool isSafe(BotPoint p) => !_turn.Enemies.Any(e => !e.IsFlying && (e.InSight || e.Age < GUESS_SECONDS) && e.Position.DistanceTo(p) < DROP_CLEAR)
            && FlyWay(heli.Position, p) != null;

        if (_drop is { } chosen && isSafe(chosen))
            return chosen;
        var camp = _camp!.Value;
        var back = Towards(camp, home.Position);
        double behind = Math.Atan2(back.Y, back.X);
        _drop = null;
        foreach (float distance in DROP_SHORT)
            foreach (int degrees in new[] { 0, 45, -45, 90, -90 })
            {
                var spot = _routes.OpenNear(PointAt(camp, behind + degrees * Math.PI / 180, distance));
                if (isSafe(spot))
                    return _drop = spot;
            }
        return null;
    }

    /// <summary>Flies the men there round any turret and drops them; with nowhere to go, back at home.</summary>
    private void DropAt(BotUnit heli, BotPoint? spot, BotBase home, bool mindsBases = false)
    {
        var to = spot ?? home.Position;
        var way = FlyWay(heli.Position, to, mindsBases) ?? [to];
        if (way.Count > 1)
            TellHeli(heli, BotOrderKind.Move, "to the drop", way);
        else
            TellHeli(heli, BotOrderKind.Deploy, "drop", way);
    }

    /// <summary>Keeps the first heli ahead of the group and any other over the base, unless they are carrying men.</summary>
    private void Scout(BotBase home, BotPoint? target, bool attacked)
    {
        if (IsAirlifting || _assault is AssaultStage.Loading or AssaultStage.Flying)
            return;
        var helis = _turn.Units.Where(u => u.Kind == BotUnitKind.Heli).ToList();
        for (int i = 0; i < helis.Count; i++)
            Scout(helis[i], i, home, target, attacked);
    }

    /// <summary>Keeps a heli where it sees most and nothing reaches it.</summary>
    private void Scout(BotUnit heli, int number, BotBase home, BotPoint? target, bool attacked)
    {

        // Someone who shouldn't be in there any more: a session picked up half way.
        if (heli.Passengers > 1 && _riders.Count == 0)
        {
            DropAt(heli, home.Position, home);
            return;
        }

        // A last man up in the air would keep the battle going for ever, and he is needed down here.
        if (_turn.Units.Count(u => u.Kind == BotUnitKind.Soldier && _turn.Units.All(h => h.Kind != BotUnitKind.Heli || h.Id != u.Carrier)) < PILOT_LEAVES)
        {
            if (!_heliTold.TryGetValue(heli.Id, out var last) || last.Goal != "get out" || (heli.State == BotUnitState.Idle && _turn.Time - last.At > REPEAT_SECONDS))
            {
                _orders.Add(new BotOrder { Kind = BotOrderKind.Exit, Units = [heli.Id], Points = [home.Position] });
                _heliTold[heli.Id] = ("get out", string.Empty, home.Position, _turn.Time);
            }
            return;
        }

        // Those who came down somewhere need it more than those who wait at home meanwhile.
        var group = _landed ?? _group;
        bool isOut = number == 0 && !attacked && group != null && target != null;
        var anchor = isOut ? group!.Value : home.Position;
        var towards = isOut ? target!.Value
            : _turn.Enemies.Where(e => IsFresh(e) && e.Position.DistanceTo(home.Position) < ALARM_RADIUS)
                .MinBy(e => e.Position.DistanceTo(home.Position))?.Position ?? _routes.Middle;
        // One looks out for the gun, another too while there is a second enemy base; else that one watches over ours.
        bool isPosted = false;
        if (_assault == AssaultStage.Posted && !attacked)
        {
            var bases = _turn.Bases.Where(b => !b.IsMine && !b.HasFallen).OrderBy(b => target is { } t ? b.Position.DistanceTo(t) : 0f).ToList();
            if (isPosted = number < bases.Count)
                (anchor, towards) = (PostOf(home), bases[number].Position);
        }
        var front = Towards(anchor, towards);
        anchor = new BotPoint(anchor.X - front.Y * number * SCOUT_APART, anchor.Y + front.X * number * SCOUT_APART);

        // With a group on its way it goes along, and with the base attacked it watches whoever does it.
        bool roams = !attacked && !(isOut && _landed == null && !_holds);
        float furthest = Math.Min(isPosted ? POST_LOOKOUT : roams ? ROAM_LEAD : SCOUT_LEAD, anchor.DistanceTo(towards));
        var straight = front;
        if (roams)
            front = Turned(straight, Roam(heli, anchor, straight, furthest));
        else
            _roams.Remove(heli.Id);

        var best = FurthestQuiet(heli, anchor, front, furthest, out var way);
        if (best == null && roams)
            best = FurthestQuiet(heli, anchor, front = straight, furthest, out way);

        if (best is not { } next)
        {
            // Turrets reach everywhere it could be: on the ground they see it much less far.
            _stations.Remove(heli.Id);
            float across = number * SCOUT_APART / 2;
            var spot = _routes.OpenNear(new BotPoint(home.Position.X - front.X * SCOUT_BACK / 3 - front.Y * across, home.Position.Y - front.Y * SCOUT_BACK / 3 + front.X * across));
            TellHeli(heli, BotOrderKind.Land, "land", [spot]);
            return;
        }

        // It stays where it is while that is good enough and still safe.
        if (_stations.TryGetValue(heli.Id, out var now) && now.DistanceTo(next) < SCOUT_SLACK && IsQuietAbove(now)
            && heli.IsFlying && FlyWay(heli.Position, now) is { } still)
            (next, way) = (now, still);
        _stations[heli.Id] = next;

        var runUp = OnMap(new BotPoint(next.X - front.X * SCOUT_RUN_UP, next.Y - front.Y * SCOUT_RUN_UP));
        if (way!.Count == 1 && FlyWay(heli.Position, runUp) is { } behind && IsQuietAbove(runUp))
            way = [.. behind, next];
        TellHeli(heli, BotOrderKind.Move, "scout", way);
    }

    /// <summary>The furthest place ahead of the anchor, or else behind it, where nothing reaches it, and the way there.</summary>
    private BotPoint? FurthestQuiet(BotUnit heli, BotPoint anchor, BotPoint front, float furthest, out List<BotPoint>? way)
    {
        way = null;
        for (float lead = furthest; lead >= -SCOUT_BACK; lead -= 15f)
        {
            var spot = OnMap(new BotPoint(anchor.X + front.X * lead, anchor.Y + front.Y * lead));
            if (IsQuietAbove(spot) && (way = FlyWay(heli.Position, spot)) != null)
                return spot;
        }
        return null;
    }

    /// <summary>
    /// Which way off the front it looks out now, in degrees. Once it has looked there long enough another way,
    /// of a few the one where it gets furthest out.
    /// </summary>
    private int Roam(BotUnit heli, BotPoint anchor, BotPoint front, float furthest)
    {
        bool isNew = !_roams.TryGetValue(heli.Id, out var roam);
        if (!isNew)
        {
            if (roam.ThereSince == null && _stations.TryGetValue(heli.Id, out var station) && heli.Position.DistanceTo(station) < ROAM_THERE)
                _roams[heli.Id] = roam = roam with { ThereSince = _turn.Time };
            if (_turn.Time - roam.Since < ROAM_SECONDS && !(_turn.Time - roam.ThereSince > ROAM_LOOK_SECONDS))
                return roam.Degrees;
        }

        int best = 0;
        float bestOut = float.NegativeInfinity;
        for (int i = 0; i < ROAM_TRIES; i++)
        {
            int degrees = _random.Next(-ROAM_ARC, ROAM_ARC + 1);
            if (!isNew && Math.Abs(degrees - roam.Degrees) < ROAM_TURN)
                continue;
            var ahead = Turned(front, degrees);
            float reached = FurthestQuiet(heli, anchor, ahead, furthest, out _) is { } spot
                ? (spot.X - anchor.X) * ahead.X + (spot.Y - anchor.Y) * ahead.Y : float.MinValue;
            if (reached <= bestOut)
                continue;
            (best, bestOut) = (degrees, reached);
        }
        // Not the old place, however near the new one is.
        _stations.Remove(heli.Id);
        _roams[heli.Id] = (best, _turn.Time, null);
        return best;
    }

    private static BotPoint Turned(BotPoint direction, int degrees)
    {
        var (sin, cos) = MathF.SinCos(degrees * MathF.PI / 180f);
        return new BotPoint(direction.X * cos - direction.Y * sin, direction.X * sin + direction.Y * cos);
    }

    /// <summary>Enemy bases none of our men has been near: there may be a turret.</summary>
    private IEnumerable<BotPoint> UncheckedBases => _turn.Bases.Where(b => !b.IsMine && !b.HasFallen
        && !((_group ?? _landed) is { } group && group.DistanceTo(b.Position) < BASE_CHECKED)).Select(b => b.Position);

    /// <summary>Whether nothing we know of, or have to expect, could hit it hovering there.</summary>
    private bool IsQuietAbove(BotPoint p) =>
        _flak.All(f => f.At.DistanceTo(p) > f.Reach)
        && UncheckedBases.All(b => b.DistanceTo(p) >= BASE_REACH)
        && !_turn.Enemies.Any(e => e.Kind == BotUnitKind.Soldier && !e.IsFlying && (e.InSight || e.Age < GUESS_SECONDS)
            && e.Position.DistanceTo(p) < RIFLES_CLEAR);

    /// <summary>
    /// Points to fly through, round every turret we know of; null when there is no such way. From
    /// inside the reach of one it leaves straight away from it.
    /// </summary>
    private List<BotPoint>? FlyWay(BotPoint from, BotPoint to, bool mindsBases = false)
    {
        var dangers = mindsBases ? _flak.Concat(UncheckedBases.Select(b => new Flak(b, _turn.Time, BASE_REACH))).ToList() : _flak;
        // At the start it may be inside; from there on it only has to get no nearer.
        bool isClear(BotPoint a, BotPoint b) => dangers.All(f =>
            DistanceToWay(f.At, a, b) is var d && (d >= f.Reach || (a == from && d >= f.At.DistanceTo(from) - 0.5f && b.DistanceTo(f.At) >= f.Reach)));

        if (isClear(from, to))
            return [to];

        const int CORNERS = 16;
        var nodes = new List<BotPoint> { from, to };
        foreach (var flak in dangers)
            for (int i = 0; i < CORNERS; i++)
            {
                // Wide enough for the straight ways between the corners to stay out of it.
                var corner = PointAt(flak.At, i * Math.Tau / CORNERS, flak.Reach * 1.05f);
                if (OnMap(corner) == corner && dangers.All(f => f.At.DistanceTo(corner) >= f.Reach))
                    nodes.Add(corner);
            }

        var length = Enumerable.Repeat(float.PositiveInfinity, nodes.Count).ToArray();
        var before = new int[nodes.Count];
        var done = new bool[nodes.Count];
        length[0] = 0f;
        while (true)
        {
            int at = -1;
            for (int i = 0; i < nodes.Count; i++)
                if (!done[i] && length[i] < float.PositiveInfinity && (at < 0 || length[i] < length[at]))
                    at = i;
            if (at < 0)
                return null;
            if (at == 1)
                break;
            done[at] = true;
            for (int i = 1; i < nodes.Count; i++)
            {
                float through = length[at] + nodes[at].DistanceTo(nodes[i]);
                if (done[i] || through >= length[i] || !isClear(nodes[at], nodes[i]))
                    continue;
                length[i] = through;
                before[i] = at;
            }
        }

        var way = new List<BotPoint>();
        for (int i = 1; i != 0; i = before[i])
            way.Add(nodes[i]);
        way.Reverse();
        return way;
    }

    private BotPoint OnMap(BotPoint p) =>
        new(Math.Clamp(p.X, MAP_EDGE, 2 * _routes.Middle.X - MAP_EDGE), Math.Clamp(p.Y, MAP_EDGE, 2 * _routes.Middle.Y - MAP_EDGE));

    /// <summary>
    /// Gives it an order, unless it is on it already. The way there is worked out anew every turn, so
    /// it counts as another one only if it ends elsewhere, or if a turret has turned up on the old one.
    /// </summary>
    private void TellHeli(BotUnit heli, BotOrderKind kind, string goal, List<BotPoint> way)
    {
        // On its way a new turret, or a rocket that has moved, means a new way.
        var flak = string.Join(' ', _flak.Select(f => f.Man == null ? "turret" : $"{f.Man} {(int)(f.At.X / FLAK_MOVED)} {(int)(f.At.Y / FLAK_MOVED)}").Order());
        if (_heliTold.TryGetValue(heli.Id, out var told) && told.Goal == goal && told.To.DistanceTo(way[^1]) < 1f)
        {
            bool stopped = heli.State == BotUnitState.Idle && _turn.Time - told.At > REPEAT_SECONDS;
            bool isThere = kind != BotOrderKind.Deploy && heli.Position.DistanceTo(way[^1]) < 10f && heli.IsFlying == (kind != BotOrderKind.Land);
            if (isThere || (!stopped && told.Flak == flak))
                return;
        }
        _heliTold[heli.Id] = (goal, flak, way[^1], _turn.Time);
        _orders.Add(new BotOrder { Kind = kind, Units = [heli.Id], Points = way });
    }
}
