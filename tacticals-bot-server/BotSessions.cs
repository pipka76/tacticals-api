using System.Collections.Concurrent;
using tacticals_api_server.Domain.Bots;
using tacticals_bot_server.Brains;

namespace tacticals_bot_server;

/// <summary>
/// Every bot being played, in memory: one brain each. One nobody has asked for a while is dropped
/// (its game server is gone); if the game server does come back, it is told to start it again.
/// </summary>
public class BotSessions(ILogger<BotSessions> logger, IConfiguration configuration) : BackgroundService
{
    private class Session(string name, IBotBrain brain)
    {
        public readonly string Name = name;
        public readonly IBotBrain Brain = brain;
        public DateTime LastUsedUtc = DateTime.UtcNow;
        public int Turns;
        public int Orders;
    }

    private readonly ConcurrentDictionary<Guid, Session> _sessions = new();
    private readonly TimeSpan _timeout = TimeSpan.FromMinutes(configuration.GetValue("BotServer:SessionTimeoutMinutes", 5));

    public int Count => _sessions.Count;

    public ArmySetup Start(BotStartRequest request)
    {
        // The one place that picks a brain.
        IBotBrain brain = new RuleBrain(NextStrategy());
        var army = brain.Start(request);
        _sessions[request.Session] = new Session(request.Name, brain);
        logger.LogInformation("{Name} starts, session {Session}, map {Width}x{Height}, strategy: {Strategy}, army: {Soldiers} soldiers, {Tanks} tanks, {Helis} helis, {Artillery} artillery, {Grenades} grenade, {Rockets} rocket, {Turrets} turret crates",
            request.Name, request.Session, request.Map.Width, request.Map.Height, brain.Strategy, army.SoldierCount, army.TankCount, army.HeliCount, army.ArtiCount, army.GrenadeCrateCount, army.RocketCrateCount, army.TurretCrateCount);
        return army;
    }

    private int _strategiesGiven;

    /// <summary>
    /// BotServer:Strategies names the strategies to play, handed out in turn ("rush,siege" pits those two
    /// against each other), for trying them out; empty, every bot draws its own.
    /// </summary>
    private string? NextStrategy()
    {
        var names = (configuration["BotServer:Strategies"] ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return names.Length == 0 ? null : names[(Interlocked.Increment(ref _strategiesGiven) - 1) % names.Length];
    }

    /// <summary>The bot's orders, or null if the session isn't known.</summary>
    public List<BotOrder>? Turn(BotTurnRequest request)
    {
        if (!_sessions.TryGetValue(request.Session, out var session))
        {
            logger.LogWarning("Turn for unknown session {Session}, the game server has to start it again", request.Session);
            return null;
        }

        // A turn the game server gave up on may still be running when the next one comes.
        lock (session)
        {
            session.LastUsedUtc = DateTime.UtcNow;
            var strategy = session.Brain.Strategy;
            var orders = session.Brain.Turn(request);
            if (session.Brain.Strategy != strategy)
                logger.LogInformation("{Name} {Time:0}s: changes from {Old} to {New}, session {Session}", session.Name, request.Time, strategy, session.Brain.Strategy, request.Session);
            if (session.Turns++ == 0)
                logger.LogInformation("{Name} plays its first turn, session {Session}: {Units} units, {Orders} orders",
                    session.Name, request.Session, request.Units.Count, orders.Count);
            session.Orders += orders.Count;
            if (orders.Count > 0)
                logger.LogDebug("{Name} {Time:0}s: {Orders}", session.Name, request.Time,
                    string.Join("; ", orders.Select(o => $"{o.Kind} {string.Join(',', o.Units)} {o.Target} {o.Points.LastOrDefault()}")));
            return orders;
        }
    }

    public void End(Guid id)
    {
        if (_sessions.TryRemove(id, out var session))
            logger.LogInformation("{Name} ends, session {Session}, after {Turns} turns and {Orders} orders", session.Name, id, session.Turns, session.Orders);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                foreach (var (id, session) in _sessions)
                    if (DateTime.UtcNow - session.LastUsedUtc > _timeout && _sessions.TryRemove(id, out _))
                        logger.LogInformation("{Name} dropped, session {Session}, not heard of for {Timeout}", session.Name, id, _timeout);
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }
}
