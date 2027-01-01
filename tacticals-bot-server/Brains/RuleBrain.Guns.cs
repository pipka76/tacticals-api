using tacticals_api_server.Domain.Bots;

namespace tacticals_bot_server.Brains;

/// <summary>
/// The guns. Each works on its own: its own place, well apart from any other gun, so that no shell reaches
/// two (LeavesOther), its own target and its own pace (FireGuns). Everyone hears where one fires from, so after
/// every shot it moves a little way, while it is loading anyway (ShiftsAfterShot). At someone walking it fires
/// ahead of him, since the shell is on its way for up to eight seconds (AimAt).
/// </summary>
public partial class RuleBrain
{
    /// <summary>Two guns' places are this far apart; nearer than GUN_APART one of them moves away.</summary>
    private const float GUN_SPACING = 120f;
    private const float GUN_APART = 80f;
    /// <summary>It moves so far after a shot, but stays this near its post.</summary>
    private const float SHIFT = 32f;
    private const float SHIFT_LEASH = 65f;
    /// <summary>The shell is out by then; and the move is over by then.</summary>
    private const double SHOT_SECONDS = 2;
    private const double SHIFT_SECONDS = 15;

    /// <summary>As Artillery's: what its shells fly at, and what pulls them down.</summary>
    private const float SHELL_SPEED = 64f;
    private const float GRAVITY = 9.81f;
    /// <summary>From our turn to the shot: the order gets there, and the barrel has to come round.</summary>
    private const double AIM_SECONDS = 2;
    /// <summary>How he moves is read from where he was over so long; with less than the least he counts as standing.</summary>
    private const double TRACK_SECONDS = 3;
    private const double TRACK_LEAST = 0.9;
    private const double WATCH_SECONDS = 1.9;
    /// <summary>Slower than this he is only shifting about.</summary>
    private const float TRACK_WALKS = 0.7f;

    /// <summary>Where each enemy in sight has been over the last TRACK_SECONDS, oldest first.</summary>
    private readonly Dictionary<string, List<(BotPoint At, double Time)>> _tracks = new();

    private void TrackEnemies()
    {
        foreach (var enemy in _turn.Enemies.Where(e => e.InSight))
        {
            if (!_tracks.TryGetValue(enemy.Id, out var track))
                _tracks[enemy.Id] = track = [];
            // Out of sight in between: nobody knows what he did meanwhile.
            if (track.Count > 0 && _turn.Time - track[^1].Time > TRACK_SECONDS)
                track.Clear();
            track.Add((enemy.Position, _turn.Time));
            track.RemoveAll(p => _turn.Time - p.Time > TRACK_SECONDS);
        }
        foreach (var id in _tracks.Where(t => _turn.Time - t.Value[^1].Time > FRESH_SECONDS + TRACK_SECONDS).Select(t => t.Key).ToList())
            _tracks.Remove(id);
    }

    private bool IsJustSeen(BotEnemy enemy) => enemy is { InSight: true, IsGunner: false } && enemy.Kind != BotUnitKind.Artillery
        && _tracks.TryGetValue(enemy.Id, out var track) && track[^1].Time - track[0].Time < WATCH_SECONDS;

    /// <summary>
    /// Where to shell someone: where he will be when the shell comes down if he goes on as he did. Less far ahead
    /// where that is too near to ours, out of range or behind trees. Who was lost a while ago, or stands, is shelled where he was.
    /// </summary>
    private BotPoint AimAt(BotUnit gun, BotEnemy enemy)
    {
        if (!IsFresh(enemy) || !_tracks.TryGetValue(enemy.Id, out var track))
            return enemy.Position;
        double seconds = track[^1].Time - track[0].Time;
        float moved = track[0].At.DistanceTo(track[^1].At);
        if (seconds < TRACK_LEAST || moved / seconds < TRACK_WALKS)
            return enemy.Position;
        var way = Towards(track[0].At, track[^1].At);
        double speed = Math.Min(moved / seconds, enemy.Kind == BotUnitKind.Soldier ? WALK_SPEED : TANK_SPEED);
        double sinceSeen = enemy.InSight ? 0 : enemy.Age;

        var at = enemy.Position;
        // The further ahead, the longer the flight: three times round is near enough.
        for (int i = 0; i < 3; i++)
        {
            double ahead = speed * (sinceSeen + AIM_SECONDS + FlightSeconds(gun.Position.DistanceTo(at)));
            at = new BotPoint(enemy.Position.X + way.X * (float)ahead, enemy.Position.Y + way.Y * (float)ahead);
        }
        foreach (float share in new[] { 1f, 0.5f })
        {
            var spot = new BotPoint(enemy.Position.X + (at.X - enemy.Position.X) * share, enemy.Position.Y + (at.Y - enemy.Position.Y) * share);
            if (OnMap(spot) == spot && CanHit(gun, spot) && IsClearOfOurs(spot))
                return spot;
        }
        return enemy.Position;
    }

    /// <summary>How long a shell flies so far, over level ground, by the flatter of its two ways.</summary>
    private static double FlightSeconds(float distance)
    {
        double angle = Math.Asin(Math.Min(1, GRAVITY * distance / (SHELL_SPEED * SHELL_SPEED))) / 2;
        return distance / (SHELL_SPEED * Math.Cos(angle));
    }

    private bool IsClearOfOurs(BotPoint at) => _turn.Units.All(u => IsOverhead(u) || u.Position.DistanceTo(at) > SHELL_SAFETY);

    private class GunMemory
    {
        public double FiredAt = double.NegativeInfinity;
        public string? Target;
        /// <summary>The last shot it has changed its place for, and when it did.</summary>
        public double ShiftedFor = double.NegativeInfinity;
        public double ShiftedAt = double.NegativeInfinity;
        /// <summary>It shifts about this place: where it stood when it began to fire.</summary>
        public BotPoint? Place;
    }

    private readonly Dictionary<string, GunMemory> _guns = new();

    private GunMemory MemoryOf(BotUnit gun)
    {
        if (!_guns.TryGetValue(gun.Id, out var memory))
            _guns[gun.Id] = memory = new GunMemory();
        return memory;
    }

    /// <summary>The nearest other gun of ours with a crew.</summary>
    private BotUnit? OtherGun(BotUnit gun) => _turn.Units.Where(u => u.Kind == BotUnitKind.Artillery && u.Id != gun.Id && u.Passengers >= CREW)
        .MinBy(u => u.Position.DistanceTo(gun.Position));

    /// <summary>
    /// Far behind whoever attacks, but near enough to shell what they meet and the base they are going
    /// for. With no attack left it goes home, where the guards see for it and it is safe behind them.
    /// </summary>
    private void MoveGun(BotUnit gun, BotPoint? lead, BotPoint goal, BotBase home, float across)
    {
        if (gun.State == BotUnitState.Fighting || IsEnemyNear(gun.Position, GUN_OVERRUN))
            return;
        var inRange = _turn.Enemies.Where(e => !e.IsFlying && IsFresh(e) && InGunRange(gun, e.Position)).ToList();
        bool isAtDoor = lead is { } leading && leading.DistanceTo(goal) < SIEGE_DISTANCE + BOUND / 2;
        // From the next place too it has to reach whom it was firing at.
        var nearest = inRange.MinBy(e => e.Position.DistanceTo(gun.Position));
        var aim = nearest?.Position ?? (_nest is { } turret && InGunRange(gun, turret) ? turret : isAtDoor && InGunRange(gun, goal) ? goal : (BotPoint?)null);
        if (ShiftsAfterShot(gun, aim, nearest == null && isAtDoor ? GUN_TO_BASE + TANK_SLACK : GUN_MAX_RANGE))
            return;
        if (gun.State != BotUnitState.Moving && LeavesOther(gun, aim))
            return;
        // It can't fire on the move, and from here it reaches them, unless trees are in the way.
        if (inRange.Any(e => _routes.CanShell(gun.Position, e.Position)))
            return;
        if (nearest is { } hidden)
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
            // Once it has fired it only stays about there.
            if (gun.Position.DistanceTo(spot) > (MemoryOf(gun).FiredAt > 0 ? SHIFT_LEASH : TANK_SLACK) && IsNews(gun, "home"))
                _orders.Add(new BotOrder { Kind = BotOrderKind.Move, Units = [gun.Id], Points = _routes.Find(gun.Position, spot, _gunTaste) });
            return;
        }

        // Once the group is at the base's door, the base is what counts.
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
        // Each to its own side, too.
        var ahead = Towards(way[^1], goal);
        var side = OnMap(new BotPoint(way[^1].X - ahead.Y * across, way[^1].Y + ahead.X * across));
        var stop = _routes.ClearingNear(side, goal, isAtDoor ? GUN_TO_BASE + TANK_SLACK : float.PositiveInfinity);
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
    /// Each gun on its own, as soon as it is loaded: at someone in sight, else where one was seen last, if there
    /// is a choice at another than the other gun; else at the base about to be attacked.
    /// </summary>
    private void FireGuns(BotPoint? enemyBase)
    {
        // Not at a gun our men are about to take, nor at a heli in the air: the shell bursts on the ground below.
        var known = _turn.Enemies.Where(e => !e.IsFlying && (IsFresh(e) || e.Age < (e.Kind == BotUnitKind.Artillery ? GUESS_GUN_SECONDS : GUESS_SECONDS))
            && !_crews.ContainsValue(e.Id))
            // A turret stays where it is: always worth a shell, as much as a vehicle in sight.
            .Concat(_nests.Select(n => new BotEnemy { Id = n.Id, Kind = BotUnitKind.Artillery, Position = n.Position, InSight = true })).ToList();
        var safe = known.Where(e => IsClearOfOurs(e.Position)).ToList();
        bool isBaseClear = enemyBase is { } shelled && _line?.Stance is not (Stance.Hold or Stance.Press or Stance.FallBack)
            && _turn.Units.All(u => IsOverhead(u) || u.Position.DistanceTo(shelled) >= SHELLED_SAFETY);

        foreach (var gun in _turn.Units.Where(u => u.Kind == BotUnitKind.Artillery && u.Passengers >= CREW))
        {
            var memory = MemoryOf(gun);
            if (_turn.Time - memory.FiredAt < GUN_RELOAD_SECONDS)
                continue;
            var others = _guns.Where(g => g.Key != gun.Id && _turn.Time - g.Value.FiredAt < GUN_RELOAD_SECONDS).Select(g => g.Value.Target).ToList();
            var best = safe.Where(e => CanHit(gun, e.Position))
                .OrderByDescending(IsFresh)
                .ThenBy(e => others.Contains(e.Id))
                .ThenByDescending(e => (e.Kind == BotUnitKind.Soldier ? 1 : 4) + known.Count(o => o.Position.DistanceTo(e.Position) < 10f))
                .FirstOrDefault();
            // Only just come into sight: a moment to see which way he goes is less than what a miss costs.
            if (best != null && IsJustSeen(best))
                continue;
            BotPoint at;
            if (best != null)
                at = AimAt(gun, best);
            // It stops a gun on the move, so only once it is where it belongs.
            else if (isBaseClear && gun.State == BotUnitState.Idle && enemyBase is { } flag
                     && CanHit(gun, flag) && gun.Position.DistanceTo(flag) + SHELLED_RADIUS < GUN_MAX_RANGE)
            {
                at = PointAt(flag, _random.NextDouble() * Math.Tau, SHELLED_RADIUS * MathF.Sqrt(_random.NextSingle()));
                _shells++;
            }
            else
                continue;
            (memory.FiredAt, memory.Target) = (_turn.Time, best?.Id);
            _orders.Add(new BotOrder { Kind = BotOrderKind.Fire, Units = [gun.Id], Points = [_routes.OpenNear(at)] });
        }
    }

    /// <summary>
    /// After every shot to another place near its post; nearer to an enemy just out of range; else back to its post.
    /// </summary>
    private void MovePostedGun(BotUnit gun, BotBase home, float across)
    {
        if (gun.State == BotUnitState.Fighting || IsEnemyNear(gun.Position, GUN_OVERRUN))
            return;
        var post = PostOf(home);
        if (across != 0f)
        {
            var front = Towards(home.Position, _routes.Middle);
            post = _routes.ClearingNear(new BotPoint(post.X - front.Y * across, post.Y + front.X * across), _routes.Middle);
        }
        var enemies = _turn.Enemies.Where(e => !e.IsFlying && IsFresh(e)).Select(e => (e.Id, e.Position))
            .Concat(_nests.Select(n => (n.Id, n.Position))).ToList();
        var inRange = enemies.Where(e => InGunRange(gun, e.Position)).Select(e => (BotPoint?)e.Position)
            .MinBy(p => p!.Value.DistanceTo(gun.Position));

        if (ShiftsAfterShot(gun, inRange, GUN_MAX_RANGE))
            return;

        if (gun.State != BotUnitState.Moving && LeavesOther(gun, inRange))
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

    /// <summary>Whether it is busy with a shot: getting it out, or moving on after it.</summary>
    private bool ShiftsAfterShot(BotUnit gun, BotPoint? aim, float range)
    {
        var memory = MemoryOf(gun);
        if (memory.FiredAt > memory.ShiftedFor)
        {
            if (_turn.Time - memory.FiredAt < SHOT_SECONDS)
                return true;
            memory.ShiftedFor = memory.FiredAt;
            if (memory.Place is not { } old || old.DistanceTo(gun.Position) > SHIFT_LEASH + SHIFT)
                memory.Place = gun.Position;
            if (ShiftFrom(gun, memory.Place.Value, aim, range) is { } next && IsNews(gun, $"shift {memory.FiredAt}"))
            {
                memory.ShiftedAt = _turn.Time;
                _orders.Add(new BotOrder { Kind = BotOrderKind.Move, Units = [gun.Id], Points = _routes.Find(gun.Position, next, _gunTaste) });
                return true;
            }
        }
        return gun.State == BotUnitState.Moving && _turn.Time - memory.ShiftedAt < SHIFT_SECONDS;
    }

    /// <summary>Another place about there, from where it still reaches whom it was firing at; away from another gun that is too near.</summary>
    private BotPoint? ShiftFrom(BotUnit gun, BotPoint place, BotPoint? aim, float range)
    {
        var other = OtherGun(gun)?.Position;
        bool isCrowded = other is { } near && near.DistanceTo(gun.Position) < GUN_APART;
        float leash = isCrowded ? float.PositiveInfinity : Math.Max(SHIFT_LEASH, gun.Position.DistanceTo(place));
        double start = _random.NextDouble() * Math.Tau;
        var spots = Enumerable.Range(0, 12).Select(i => PointAt(gun.Position, start + i * Math.Tau / 12, SHIFT))
            .Where(spot => OnMap(spot) == spot && spot.DistanceTo(place) <= leash && _routes.OpenNear(spot).DistanceTo(spot) <= 1f
                && (aim is not { } at || (at.DistanceTo(spot) >= GUN_MIN_RANGE && at.DistanceTo(spot) <= range && _routes.CanShell(spot, at)))
                && (isCrowded || other is not { } apart || apart.DistanceTo(spot) >= GUN_APART)).ToList();
        if (spots.Count == 0)
            return null;
        return isCrowded ? spots.MaxBy(spot => spot.DistanceTo(other!.Value)) : spots[0];
    }

    /// <summary>Whether it stands too near another gun and moves away; only one of the two does.</summary>
    private bool LeavesOther(BotUnit gun, BotPoint? aim)
    {
        if (OtherGun(gun) is not { } other || other.Position.DistanceTo(gun.Position) >= GUN_APART || string.CompareOrdinal(gun.Id, other.Id) < 0)
            return false;
        var away = Towards(other.Position, gun.Position);
        double angle = Math.Atan2(away.Y, away.X);
        foreach (int degrees in new[] { 0, 30, -30, 60, -60, 90, -90, 120, -120, 150, -150, 180 })
        {
            var spot = PointAt(other.Position, angle + degrees * Math.PI / 180, GUN_SPACING);
            if (OnMap(spot) != spot || _routes.OpenNear(spot).DistanceTo(spot) > 1f
                || (aim is { } at && !(at.DistanceTo(spot) >= GUN_MIN_RANGE && at.DistanceTo(spot) <= GUN_MAX_RANGE && _routes.CanShell(spot, at))))
                continue;
            if (IsNews(gun, "away from the other"))
                _orders.Add(new BotOrder { Kind = BotOrderKind.Move, Units = [gun.Id], Points = _routes.Find(gun.Position, spot, _gunTaste) });
            return true;
        }
        return false;
    }
}
