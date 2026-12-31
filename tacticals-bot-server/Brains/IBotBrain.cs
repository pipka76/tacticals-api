using tacticals_api_server.Domain.Bots;

namespace tacticals_bot_server.Brains;

/// <summary>
/// What plays one bot for one battle. Its calls never overlap. It may have to pick up a battle under
/// way: after a restart of the Bot server, Start is followed by a turn from the middle of it.
/// </summary>
public interface IBotBrain
{
    /// <summary>What it has set out to do, for the log.</summary>
    string Strategy { get; }

    /// <summary>The battlefield; returns the army to bring (it has to fit the army grid, ArmyLimits in the game).</summary>
    ArmySetup Start(BotStartRequest request);

    /// <summary>What the team knows now; returns the orders to give. Units carry on with their last one otherwise.</summary>
    List<BotOrder> Turn(BotTurnRequest turn);
}
