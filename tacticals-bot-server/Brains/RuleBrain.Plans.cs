using tacticals_api_server.Domain.Bots;

namespace tacticals_bot_server.Brains;

/// <summary>
/// Changing plans. An attack that has lost half its men goes home to the others (WatchAttack); from there
/// they go out again by another strategy, one that what is left of the army can play (SwitchPlan) - but only with
/// good odds (IsWorthAttacking). Without, everyone stays and holds the base, however long the battle lasts
/// (_stays): a last stand far from home only gives the base away. Some always stay as guards.
/// </summary>
public partial class RuleBrain
{
    /// <summary>From here on nobody waits any longer for guns, recruits or a first flight (IsLate).</summary>
    private const double NO_WAITING_SECONDS = 480;
    /// <summary>Fewer than so many aren't an attack that can be beaten: they go through with it.</summary>
    private const int ATTACK_SIZE = 4;
    /// <summary>Within this of the flag they are back.</summary>
    private const float REGROUPED = 100f;
    /// <summary>They run so long; after that they fight whoever they meet on the way.</summary>
    private const double RUN_SECONDS = 25;
    private const double REGROUP_SECONDS = 240;
    /// <summary>About how many men an army has; what the enemies must still have, less those we know dead.</summary>
    private const int ARMY_MEN = 18;
    /// <summary>So many times as many as the enemy have to go, and at least so many. A tank counts for several.</summary>
    private const float GOOD_ODDS = 1.2f;
    private const int MIN_ATTACK = 3;
    private const int TANK_AS_MEN = 4;
    /// <summary>An enemy who was known a turn ago and isn't now is dead, unless he was simply lost for as long as anyone is remembered (60 s).</summary>
    private const float FORGOTTEN_SECONDS = 55f;

    /// <summary>Everyone who has gone out with this attack, dead or alive.</summary>
    private readonly HashSet<string> _sent = new();
    /// <summary>Since when what is left of the attack is on its way home.</summary>
    private double? _regroupSince;
    /// <summary>Whether anyone has ever been sent to the villagers' camp.</summary>
    private bool _wentToCamp;
    /// <summary>Everyone holds the base, until an attack is worth it.</summary>
    private bool _stays;
    /// <summary>Enemy soldiers known the last turn, and all those known dead.</summary>
    private Dictionary<string, float> _knownMen = new();
    private readonly HashSet<string> _killed = new();

    private bool IsLate => _turn.Time - _startedAt > NO_WAITING_SECONDS;

    private void CountKills()
    {
        var known = _turn.Enemies.Where(e => e.Kind == BotUnitKind.Soldier).ToDictionary(e => e.Id, e => e.InSight ? 0f : e.Age);
        _killed.UnionWith(_knownMen.Where(m => m.Value < FORGOTTEN_SECONDS && !known.ContainsKey(m.Key)).Select(m => m.Key));
        _killed.ExceptWith(known.Keys);
        _knownMen = known;
    }

    /// <summary>How many men stay as guards of so many on foot.</summary>
    private int GuardsOf(int men) => Math.Min(_plan.Guards, (int)Math.Ceiling(men * GUARD_SHARE));

    /// <summary>
    /// Whether those who could go would have good odds: against all the men one enemy must have left, by the kills we
    /// know of, or all we know of if that is more. And with something against a tank or a manned turret, if there is one.
    /// </summary>
    private bool IsWorthAttacking()
    {
        int enemyBases = _turn.Bases.Count(b => !b.IsMine && !b.HasFallen);
        if (enemyBases == 0)
            return false;
        var men = _turn.Units.Where(u => u.Kind == BotUnitKind.Soldier && u.State != BotUnitState.Inside && !_crews.ContainsKey(u.Id)).ToList();
        int going = men.Count - GuardsOf(men.Count);
        // One of them stays with the guards.
        int tanks = Math.Max(0, _turn.Units.Count(u => u.Kind == BotUnitKind.Tank && u.Passengers >= CREW) - 1);
        bool hasGun = _turn.Units.Any(u => u.Kind == BotUnitKind.Artillery && u.Passengers >= CREW);
        if (_turn.Enemies.Any(e => e.Kind == BotUnitKind.Tank) && tanks == 0 && men.All(m => !m.HasRocket) && men.Count(m => m.HasGrenade) < 2)
            return false;
        if (_nests.Count > 0 && tanks == 0 && !hasGun)
            return false;
        float left = Math.Max(_knownMen.Count, (float)(ARMY_MEN * enemyBases - _killed.Count) / enemyBases);
        return going >= MIN_ATTACK && going + tanks * TANK_AS_MEN >= GOOD_ODDS * left;
    }

    /// <summary>Ends the waiting at home once an attack is worth it.</summary>
    private void ConsiderGoing(List<BotUnit> free, BotBase home, bool attacked)
    {
        if (!_stays || attacked || !IsWorthAttacking())
            return;
        _stays = false;
        SwitchPlan();
        SplitAnew(free, home);
    }

    /// <summary>
    /// Notes who is out attacking, and calls the attack off once half of them are dead: unless they are taking the
    /// base, or are at its door and not outnumbered.
    /// </summary>
    private void WatchAttack(List<BotUnit> attackers)
    {
        if (_regroupSince != null || _holds || _stays || IsCampFlownTo)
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
        else
            _regroupSince = _turn.Time;
    }

    /// <summary>
    /// Leads what is left of the attack home. Returns those who are there already; once all are, or it takes too
    /// long, everyone stays until another attack is worth it.
    /// </summary>
    private List<BotUnit> Regroup(List<BotUnit> attackers, BotBase home)
    {
        double since = _turn.Time - _regroupSince!.Value;
        var back = attackers.Where(a => a.Position.DistanceTo(home.Position) < REGROUPED).ToList();
        if (back.Count == attackers.Count || since > REGROUP_SECONDS)
        {
            _regroupSince = null;
            _stays = true;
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
        int guards = GuardsOf(men.Count);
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
            // They have waited already.
            && !p.Holds);
        _tankStaysHome = !_plan.TanksAttack;
        _sent.Clear();
        (_target, _via, _line) = (null, null, null);
        _holds = false;
    }
}
