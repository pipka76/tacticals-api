using System.Collections.Concurrent;

namespace tacticals_api_server.Domain;

public enum BattleResult
{
	Ok,
	NotFound,
	Forbidden,
	Conflict
}

/// <summary>
/// In-memory lobby state. Players and the owner are identified by profile id (from the login
/// token). Mutations of a battle's peer list happen under lock(battle).
/// </summary>
public class BattleRegistry
{
	private static ConcurrentDictionary<Guid, Battle> _battles = new();
	private static readonly object _registerLock = new();
	/// <summary>Bots included: the game has a team for each.</summary>
	public const int MAX_PLAYERS = 4;
	public const int MAX_SPECTATORS = 4;

	/// <summary>Creates a battle owned by (and already joined by) the caller; null if the name is taken.</summary>
	public static Battle RegisterNewBattle(string name, string mapName, Guid ownerId, string ownerName)
	{
		lock (_registerLock)
		{
			if (_battles.Values.Any(b => b.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase)))
				return null;

			// Host/Port stay empty until the game server is started (see MarkRunning).
			var b = new Battle()
			{
				ID = Guid.NewGuid(),
				Name = name,
				Owner = ownerId,
				IsRunning = false,
				MapName = mapName,
				Peers = new List<Peer>() { new Peer() { Id = ownerId, Name = ownerName, IsReady = false } },
				Port = 0
			};

			_battles[b.ID] = b;
			return b;
		}
	}

	public static BattleResult JoinBattle(Guid id, Guid profileId, string name)
	{
		if (!_battles.TryGetValue(id, out Battle battle))
			return BattleResult.NotFound;

		lock (battle)
		{
			if (battle.Peers.Any(p => p.Id == profileId))
				return BattleResult.Ok;

			if (battle.IsRunning)
				return BattleResult.Conflict;

			// A spectator sees every team's side, so nobody plays in a battle that is watched.
			bool watched = IsWatched(battle);
			if (watched ? battle.Peers.Count(p => p.IsSpectator) >= MAX_SPECTATORS : battle.Peers.Count >= MAX_PLAYERS)
				return BattleResult.Conflict;

			battle.Peers.Add(new Peer() { Id = profileId, Name = name, IsReady = watched, IsSpectator = watched });
			return BattleResult.Ok;
		}
	}

	/// <summary>Leaves a battle that hasn't started; the owner leaving disbands it.</summary>
	public static BattleResult LeaveBattle(Guid id, Guid profileId)
	{
		if (!_battles.TryGetValue(id, out Battle battle))
			return BattleResult.NotFound;

		lock (battle)
		{
			if (battle.IsRunning)
				return BattleResult.Conflict;

			if (battle.Owner == profileId)
			{
				_battles.TryRemove(id, out _);
				return BattleResult.Ok;
			}

			battle.Peers.RemoveAll(p => p.Id == profileId);
			return BattleResult.Ok;
		}
	}

	/// <summary>Only bots play in it; its people watch.</summary>
	private static bool IsWatched(Battle battle) => battle.Peers.Any(p => p.IsSpectator);

	private static int FighterCount(Battle battle) => battle.Peers.Count(p => !p.IsSpectator);

	/// <summary>
	/// Owner only, before the start: watches the bots fight instead of playing, or plays after all.
	/// Conflict while another person is in the battle, or when bots have taken every player's place.
	/// </summary>
	public static BattleResult SetSpectating(Guid id, Guid callerId, bool spectate)
	{
		if (!_battles.TryGetValue(id, out Battle battle))
			return BattleResult.NotFound;

		lock (battle)
		{
			if (battle.Owner != callerId)
				return BattleResult.Forbidden;

			var owner = battle.Peers.First(p => p.Id == callerId);
			if (owner.IsSpectator == spectate)
				return BattleResult.Ok;

			if (battle.IsRunning || battle.Peers.Any(p => !p.IsBot && p != owner)
				|| !spectate && FighterCount(battle) >= MAX_PLAYERS)
				return BattleResult.Conflict;

			owner.IsSpectator = spectate;
			owner.IsReady = spectate;
			return BattleResult.Ok;
		}
	}

	/// <summary>Owner only, before the start: a bot takes a player's place. It is ready from the beginning.</summary>
	public static BattleResult AddBot(Guid id, Guid callerId)
	{
		if (!_battles.TryGetValue(id, out Battle battle))
			return BattleResult.NotFound;

		lock (battle)
		{
			if (battle.Owner != callerId)
				return BattleResult.Forbidden;

			if (battle.IsRunning || FighterCount(battle) >= MAX_PLAYERS)
				return BattleResult.Conflict;

			int number = 1;
			while (battle.Peers.Any(p => p.IsBot && p.Name == $"Bot {number}"))
				number++;
			battle.Peers.Add(new Peer() { Id = Guid.NewGuid(), Name = $"Bot {number}", IsReady = true, IsBot = true });
			return BattleResult.Ok;
		}
	}

	/// <summary>Owner only, before the start. Removes bots alone, never a player.</summary>
	public static BattleResult RemoveBot(Guid id, Guid callerId, Guid botId)
	{
		if (!_battles.TryGetValue(id, out Battle battle))
			return BattleResult.NotFound;

		lock (battle)
		{
			if (battle.Owner != callerId)
				return BattleResult.Forbidden;

			if (battle.IsRunning)
				return BattleResult.Conflict;

			return battle.Peers.RemoveAll(p => p.IsBot && p.Id == botId) > 0 ? BattleResult.Ok : BattleResult.NotFound;
		}
	}

	public static BattleResult SetReady(Guid id, Guid profileId, bool isReady)
	{
		if (!_battles.TryGetValue(id, out Battle battle))
			return BattleResult.NotFound;

		lock (battle)
		{
			var peer = battle.Peers.FirstOrDefault(p => p.Id == profileId);
			if (peer == null)
				return BattleResult.Forbidden;

			peer.IsReady = isReady || peer.IsSpectator;
			return BattleResult.Ok;
		}
	}

	public static bool IsMember(Guid id, Guid profileId)
	{
		if (!_battles.TryGetValue(id, out Battle battle))
			return false;

		lock (battle)
		{
			return battle.Peers.Any(p => p.Id == profileId);
		}
	}

	/// <summary>How many play in it, bots included and spectators not; 0 if there is no such battle.</summary>
	public static int GetFighterCount(Guid id)
	{
		if (!_battles.TryGetValue(id, out Battle battle))
			return 0;

		lock (battle)
		{
			return FighterCount(battle);
		}
	}

	public static bool IsSpectator(Guid id, Guid profileId)
	{
		if (!_battles.TryGetValue(id, out Battle battle))
			return false;

		lock (battle)
		{
			return battle.Peers.Any(p => p.Id == profileId && p.IsSpectator);
		}
	}

	public static IList<Battle> GetRegisteredBattles(bool? running = null)
	{
		if (running.HasValue)
			return _battles.Values.Where(b => b.IsRunning == running).ToList();

		return _battles.Values.ToList();
	}

	/// <summary>Owner only, and every joined player (owner included) must be ready. A watched one needs two bots. Ok again once running.</summary>
	public static BattleResult CanStartBattle(Guid battleId, Guid profileId)
	{
		if (!_battles.TryGetValue(battleId, out Battle battle))
			return BattleResult.NotFound;

		lock (battle)
		{
			if (battle.Owner != profileId)
				return BattleResult.Forbidden;

			if (!battle.IsRunning && (!battle.Peers.All(p => p.IsReady) || IsWatched(battle) && FighterCount(battle) < 2))
				return BattleResult.Conflict;

			return BattleResult.Ok;
		}
	}

	/// <summary>
	/// Records the public endpoint of the battle's game server. Returns false if the battle
	/// disappeared while its server was starting.
	/// </summary>
	public static bool MarkRunning(Guid battleId, string host, int port)
	{
		if (!_battles.TryGetValue(battleId, out Battle battle))
			return false;

		lock (battle)
		{
			battle.Host = host;
			battle.Port = port;
			battle.IsRunning = true;
			return true;
		}
	}

	public static void RemoveBattle(Guid battleId)
	{
		_battles.TryRemove(battleId, out _);
	}

	public static BattleResult FinishBattle(Guid battleId, Guid profileId)
	{
		if (!_battles.TryGetValue(battleId, out Battle battle))
			return BattleResult.NotFound;

		if (battle.Owner != profileId)
			return BattleResult.Forbidden;

		_battles.TryRemove(battleId, out _);
		return BattleResult.Ok;
	}

	public static Battle GetBattle(Guid id)
	{
		if (_battles.TryGetValue(id, out Battle battle))
		{
			return battle;
		}

		return null;
	}
}
