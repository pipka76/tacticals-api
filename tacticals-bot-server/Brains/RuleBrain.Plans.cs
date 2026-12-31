using tacticals_api_server.Domain.Bots;

namespace tacticals_bot_server.Brains;

/// <summary>
/// Changing plans. An attack that has lost half its men goes home to the others (WatchAttack); from there
/// everyone goes out again by another strategy, one that what is left of the army can play (SwitchPlan).
/// Once the battle has lasted NO_WAITING_SECONDS nobody waits for anything any more (IsLate).
/// </summary>
public partial class RuleBrain
{
    private const double NO_WAITING_SECONDS = 480;
    /// <summary>Fewer than so many aren't an attack that can be beaten: they go through with it.</summary>
    private const int ATTACK_SIZE = 4;
    /// <summary>With fewer than so many on foot at home there is no new attack yet: they keep the base (SallyOut).</summary>
    private const int NEW_ATTACK_SIZE = 6;
    /// <summary>Within this of the flag they are back.</summary>
    private const float REGROUPED = 100f;
    /// <summary>They run so long; after that they fight whoever they meet on the way.</summary>
    private const double RUN_SECONDS = 25;
    private const double REGROUP_SECONDS = 240;
    /// <summary>Whoever beat the attack is there by then, if he is coming.</summary>
    private const double NEXT_HOLD_SECONDS = 90;

    /// <summary>Everyone who has gone out with this attack, dead or alive.</summary>
    private readonly HashSet<string> _sent = new();
    /// <summary>Since when what is left of the attack is on its way home.</summary>
    private double? _regroupSince;
    /// <summary>Whether anyone has ever been sent to the villagers' camp.</summary>
    private bool _wentToCamp;
    private bool _allOut;

    private bool IsLate => _turn.Time - _startedAt > NO_WAITING_SECONDS;

    /// <summary>
    /// Notes who is out attacking, and calls the attack off once half of them are dead: unless they are taking the
    /// base, or are at its door and not outnumbered.
    /// </summary>
    private void WatchAttack(List<BotUnit> attackers)
    {
        if (_regroupSince != null || _holds || IsCampFlownTo)
            return;
        _sent.UnionWith(attackers.Select(a => a.Id));
        int left = _turn.Units.Count(u => _sent.Contains(u.Id));
        if (_sent.Count < ATTACK_SIZE || left > _sent.Count / 2)
            return;

        if (attackers.Count > 0 && _target is { } index)
        {
            var goal = _turn.Bases[index];
            var middle = MiddleOf(attackers.Select(a => a.Position).ToList());
            int enemies = _turn.Enemies.Count(e => (e.InSight || e.Age < CONTACT_SECONDS) && !e.IsFlying && e.Position.DistanceTo(middle) < CONTACT_RADIUS);
            if (goal.CaptureProgress > 0f || (middle.DistanceTo(goal.Position) < SIEGE_DISTANCE && attackers.Count >= enemies))
                return;
        }
        if (_post != null)
            // An airborne army goes back to waiting with its gun.
            BeginPost();
        else if (IsLate)
            // No time to go home first.
            SwitchPlan();
        else
            _regroupSince = _turn.Time;
    }

    /// <summary>
    /// Leads what is left of the attack home. Returns those who are there already; once all are, or it takes too
    /// long, the next attack begins.
    /// </summary>
    private List<BotUnit> Regroup(List<BotUnit> attackers, List<BotUnit> free, BotBase home)
    {
        double since = _turn.Time - _regroupSince!.Value;
        var back = attackers.Where(a => a.Position.DistanceTo(home.Position) < REGROUPED).ToList();
        if (back.Count == attackers.Count || since > REGROUP_SECONDS || IsLate)
        {
            _regroupSince = null;
            SwitchPlan();
            SplitAnew(free, home);
            return attackers;
        }
        foreach (var man in attackers.Except(back))
        {
            if (since < RUN_SECONDS)
                GoTo(man, home.Position, "run");
            else if (man.State != BotUnitState.Fighting)
                PatrolTo(man, home.Position, "regroup");
        }
        return back;
    }

    /// <summary>Who keeps the base and who goes, among those on foot; a strategy that goes by the camp sends some ahead to it.</summary>
    private void SplitAnew(List<BotUnit> free, BotBase home)
    {
        var men = free.Where(s => !_campSquad.Contains(s.Id)).OrderBy(s => s.Position.DistanceTo(home.Position)).ToList();
        _guards.ExceptWith(men.Select(m => m.Id));
        int guards = IsLate ? 1 : men.Count < NEW_ATTACK_SIZE ? men.Count : Math.Min(_plan.Guards, (int)Math.Ceiling(men.Count * GUARD_SHARE));
        _guards.UnionWith(men.Take(guards).Select(m => m.Id));
        if (!_plan.ViaCamp || _wentToCamp || guards == men.Count)
            return;
        _campDone = false;
        _atCampSince = null;
        _campGatherLeft = CAMP_GATHER_SECONDS;
        SendToCamp(men.Skip(guards).ToList());
    }

    private void SendToCamp(List<BotUnit> men)
    {
        foreach (var soldier in men.OrderBy(s => s.Position.DistanceTo(_camp!.Value)).Take(Math.Min(_plan.CampSquad, men.Count / 2)))
            _campSquad.Add(soldier.Id);
        _wentToCamp |= _campSquad.Count > 0;
    }

    /// <summary>Another strategy than the last, drawn from those that what is left can play. The next attack picks its base and way anew.</summary>
    private void SwitchPlan()
    {
        bool has(BotUnitKind kind) => _turn.Units.Any(u => u.Kind == kind && u.Passengers >= (kind == BotUnitKind.Artillery ? CREW : 1));
        // Not the airborne one: it is made for an army that is fresh, and an enemy whose own is far from home.
        _plan = AttackPlan.PickNext(_random, _plan, p => !p.IsAirborne
            && (p.Shells == 0 || has(BotUnitKind.Artillery))
            && (p.Name != "armour" || has(BotUnitKind.Tank))
            && (!p.ViaCamp || (_camp != null && !_wentToCamp && !IsLate))
            && !(p.Holds && IsLate));
        _tankStaysHome = !_plan.TanksAttack && !IsLate;
        _sent.Clear();
        (_target, _via, _line) = (null, null, null);
        _holds = _plan.Holds;
        _lastAttacked = null;
        _holdUntil = _turn.Time + NEXT_HOLD_SECONDS + HOLD_LONGER * _random.NextDouble();
    }

    /// <summary>Late in the battle everyone goes, all but one man; he stays at the turret, if we have one.</summary>
    private void GoAllOut()
    {
        // An airborne attack has its own end, and waits after it (RuleBrain.Airborne).
        if (_allOut || !IsLate || _assault != AssaultStage.Over || _post != null)
            return;
        _allOut = true;
        _holds = false;
        _tankStaysHome = false;
        _campDone = true;
        _campSquad.Clear();
        ReleaseGuards(1);
    }

    private void ReleaseGuards(int staying)
    {
        foreach (var id in _guards.OrderBy(id => _turn.Turrets.Any(t => t.Id == _turn.Units.First(u => u.Id == id).Carrier))
                     .Take(Math.Max(0, _guards.Count - staying)).ToList())
            _guards.Remove(id);
    }
}
