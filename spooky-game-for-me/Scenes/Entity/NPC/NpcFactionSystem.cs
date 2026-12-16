using Godot;
using System;
using System.Collections.Generic;

public enum NpcFaction
{
	None,
	Cultist,
	Cataphile,
	Police
}

public enum SquadRole
{
	None,
	GuardHome,
	Resting,
	Patrol,
	Scavenge,
	FollowLeader
}

public enum CataphileEncounterReaction
{
	PassBy,
	Hide
}

// Tracks a group of same-faction NPCs that share a home area or travel together,
// coordinating duty delegation (patrol vs. rest vs. scavenging) and mutual threat alerts.
public sealed class NpcSquad
{
	public readonly int SquadId;
	public readonly NpcFaction Faction;
	public Vector3 HomePosition;
	public readonly List<NoiseInvestigator> Members = new();
	public NoiseInvestigator Leader;
	public Vector3 SharedRoamGoal;
	public bool HasSharedRoamGoal;
	public Node3D ActiveThreat;
	public Vector3 ActiveThreatPos;
	public double ThreatAlertUntilSeconds;

	public NpcSquad(int squadId, NpcFaction faction, Vector3 homePosition)
	{
		SquadId = squadId;
		Faction = faction;
		HomePosition = homePosition;
	}

	public void PruneDeadMembers()
	{
		for (int i = Members.Count - 1; i >= 0; i--)
		{
			NoiseInvestigator m = Members[i];
			if (m == null || !GodotObject.IsInstanceValid(m) || m.IsDead)
			{
				Members.RemoveAt(i);
			}
		}

		if (Leader == null || !GodotObject.IsInstanceValid(Leader) || Leader.IsDead || !Members.Contains(Leader))
		{
			Leader = Members.Count > 0 ? Members[0] : null;
		}
	}
}

// Central lightweight coordinator for NPC factions, squad membership, responsibility delegation,
// inter-faction hostility, and Cataphile group-to-group encounter decisions.
public static class NpcFactionCoordinator
{
	private static readonly Dictionary<int, NpcSquad> Squads = new();
	private static readonly Dictionary<(int, int), (CataphileEncounterReaction Reaction, double ExpiresAt)> CataphileEncounters = new();
	private static readonly List<NoiseInvestigator> AllNpcs = new();
	private static readonly Dictionary<(ulong, ulong), double> DistantEncounterCooldowns = new();
	private static readonly RandomNumberGenerator Rng = new();
	private static int _nextSquadId = 1;

	static NpcFactionCoordinator()
	{
		Rng.Randomize();
	}

	public static void ClearAll()
	{
		Squads.Clear();
		CataphileEncounters.Clear();
		AllNpcs.Clear();
		DistantEncounterCooldowns.Clear();
		_nextSquadId = 1;
	}

	public static void RegisterNpc(NoiseInvestigator npc)
	{
		if (npc != null && !AllNpcs.Contains(npc))
		{
			AllNpcs.Add(npc);
		}
	}

	public static void UnregisterNpc(NoiseInvestigator npc)
	{
		if (npc != null)
		{
			AllNpcs.Remove(npc);
		}
	}

	public static IReadOnlyList<NoiseInvestigator> GetAllLiveNpcs()
	{
		for (int i = AllNpcs.Count - 1; i >= 0; i--)
		{
			NoiseInvestigator npc = AllNpcs[i];
			if (npc == null || !GodotObject.IsInstanceValid(npc) || npc.IsDead)
			{
				AllNpcs.RemoveAt(i);
			}
		}
		return AllNpcs;
	}

	// Rate-limits simplified distant NPC-to-NPC encounters per pair so both sides don't double-resolve in the same tick.
	public static bool CanResolveDistantPairEncounter(NoiseInvestigator a, NoiseInvestigator b, double cooldownSeconds = 4.0)
	{
		if (a == null || b == null)
			return false;

		ulong idA = a.GetInstanceId();
		ulong idB = b.GetInstanceId();
		var key = idA < idB ? (idA, idB) : (idB, idA);
		double now = Time.GetTicksMsec() * 0.001;

		if (DistantEncounterCooldowns.TryGetValue(key, out double nextAllowed) && now < nextAllowed)
			return false;

		DistantEncounterCooldowns[key] = now + cooldownSeconds;
		return true;
	}

	public static NpcSquad CreateSquad(NpcFaction faction, Vector3 homePosition)
	{
		int id = _nextSquadId++;
		var squad = new NpcSquad(id, faction, homePosition);
		Squads[id] = squad;
		return squad;
	}

	public static NpcSquad GetSquad(int squadId)
	{
		if (squadId <= 0 || !Squads.TryGetValue(squadId, out NpcSquad squad))
			return null;

		squad.PruneDeadMembers();
		return squad;
	}

	public static void RegisterMember(int squadId, NoiseInvestigator npc)
	{
		if (npc == null || squadId <= 0 || !Squads.TryGetValue(squadId, out NpcSquad squad))
			return;

		squad.PruneDeadMembers();
		if (!squad.Members.Contains(npc))
		{
			squad.Members.Add(npc);
		}
		squad.Leader ??= npc;
	}

	public static void UnregisterMember(int squadId, NoiseInvestigator npc)
	{
		if (npc == null || squadId <= 0 || !Squads.TryGetValue(squadId, out NpcSquad squad))
			return;

		squad.Members.Remove(npc);
		squad.PruneDeadMembers();
	}

	// Same-faction allies cooperate. Cataphiles are a looser faction: only members of the
	// same Cataphile group are treated as friendly allies; separate Cataphile groups use encounter rolls.
	public static bool IsFriendly(NoiseInvestigator a, NoiseInvestigator b)
	{
		if (a == null || b == null)
			return false;
		if (a == b)
			return true;
		if (a.Faction == NpcFaction.None || b.Faction == NpcFaction.None)
			return false;
		if (a.Faction != b.Faction)
			return false;

		if (a.Faction == NpcFaction.Cataphile)
		{
			return a.SquadId > 0 && a.SquadId == b.SquadId;
		}

		return true;
	}

	public static bool IsHostileToPlayer(NpcFaction faction)
	{
		return faction switch
		{
			NpcFaction.Cultist => true,
			NpcFaction.Police => true,
			NpcFaction.Cataphile => false,
			_ => true
		};
	}

	public static bool IsAvoidantFaction(NpcFaction faction)
	{
		return faction == NpcFaction.Cataphile;
	}

	// Determines whether 'observer' treats 'other' as a hostile target to engage/ambush.
	public static bool IsHostileToNpc(NoiseInvestigator observer, NoiseInvestigator other)
	{
		if (observer == null || other == null || observer == other || other.IsDead)
			return false;
		if (IsFriendly(observer, other))
			return false;

		return observer.Faction switch
		{
			NpcFaction.Cultist => true,
			NpcFaction.Police => true,
			NpcFaction.Cataphile => false,
			_ => false
		};
	}

	// Determines whether 'observer' wants to hide/avoid 'other' upon seeing them.
	public static bool ShouldAvoidNpc(NoiseInvestigator observer, NoiseInvestigator other)
	{
		if (observer == null || other == null || observer == other || other.IsDead)
			return false;
		if (IsFriendly(observer, other))
			return false;

		if (observer.Faction == NpcFaction.Cataphile)
		{
			// Two separate Cataphile groups either run & hide from each other or casually pass by
			if (other.Faction == NpcFaction.Cataphile)
			{
				return ResolveCataphileGroupEncounter(observer.SquadId, other.SquadId) == CataphileEncounterReaction.Hide;
			}
			return true;
		}

		return observer.IsSqueamishOrAfraid || observer.ShouldFleeFromThreats;
	}

	// Caches a shared decision per pair of Cataphile squads so both groups react consistently
	// during the same encounter (either hiding from each other or passing by).
	public static CataphileEncounterReaction ResolveCataphileGroupEncounter(int squadA, int squadB)
	{
		int low = Math.Min(squadA, squadB);
		int high = Math.Max(squadA, squadB);
		var key = (low, high);
		double now = Time.GetTicksMsec() * 0.001;

		if (CataphileEncounters.TryGetValue(key, out var cached) && now < cached.ExpiresAt)
		{
			return cached.Reaction;
		}

		CataphileEncounterReaction reaction = Rng.Randf() < 0.50f
			? CataphileEncounterReaction.Hide
			: CataphileEncounterReaction.PassBy;

		CataphileEncounters[key] = (reaction, now + 45.0);
		return reaction;
	}

	// Delegates responsibilities across members of the same squad so NPCs coordinate who patrols,
	// who rests/guards home, and who travels together to search for supplies.
	public static SquadRole RequestNextRoutineRole(SurvivalInvestigator requester, bool needsSupplies, bool needsRest)
	{
		NpcSquad squad = GetSquad(requester.SquadId);
		if (squad == null || squad.Members.Count <= 1)
		{
			if (needsRest) return SquadRole.Resting;
			return needsSupplies ? SquadRole.Scavenge : SquadRole.Patrol;
		}

		if (needsRest)
			return SquadRole.Resting;

		int activePatrols = 0;
		int activeScavengers = 0;
		int restingOrHome = 0;

		for (int i = 0; i < squad.Members.Count; i++)
		{
			if (squad.Members[i] is not SurvivalInvestigator member || member == requester)
				continue;

			switch (member.CurrentRoutine)
			{
				case SurvivalInvestigator.SurvivalRoutine.Patrolling:
					activePatrols++;
					break;
				case SurvivalInvestigator.SurvivalRoutine.Scavenging:
				case SurvivalInvestigator.SurvivalRoutine.MovingToItem:
					activeScavengers++;
					break;
				case SurvivalInvestigator.SurvivalRoutine.AtHome:
				case SurvivalInvestigator.SurvivalRoutine.Resting:
					restingOrHome++;
					break;
			}
		}

		switch (requester.Faction)
		{
			case NpcFaction.Cultist:
				// Cultists travel solitarily and prefer staying in their home area with their friends.
				// If a friend is already out patrolling or scavenging, stay and guard/wait at home.
				if (activePatrols + activeScavengers >= 1)
					return SquadRole.GuardHome;
				if (needsSupplies)
					return SquadRole.Scavenge;
				// Even when nobody is out, cultists frequently prefer staying home together
				return Rng.Randf() < 0.45f ? SquadRole.Patrol : SquadRole.GuardHome;

			case NpcFaction.Cataphile:
				// Cataphiles travel together in their group: followers stick with their leader.
				if (squad.Leader != requester && squad.Leader is SurvivalInvestigator leaderSurv && GodotObject.IsInstanceValid(leaderSurv))
				{
					if (leaderSurv.CurrentRoutine == SurvivalInvestigator.SurvivalRoutine.Resting)
						return requester.Fatigue > 0.35f ? SquadRole.Resting : SquadRole.GuardHome;
					return SquadRole.FollowLeader;
				}
				return needsSupplies || Rng.Randf() < 0.65f ? SquadRole.Scavenge : SquadRole.Patrol;

			case NpcFaction.Police:
				// Police delegate duties: keep at least one officer out on long patrol while another rests/guards,
				// or send a second officer on supplies/patrol if everyone is rested.
				if (activePatrols == 0)
					return SquadRole.Patrol;
				if (needsSupplies && activeScavengers == 0)
					return SquadRole.Scavenge;
				if (restingOrHome == 0 && requester.Fatigue > 0.35f)
					return SquadRole.Resting;
				return Rng.Randf() < 0.72f ? SquadRole.Patrol : SquadRole.GuardHome;

			default:
				return needsSupplies ? SquadRole.Scavenge : SquadRole.Patrol;
		}
	}

	// Alerts same-squad (and nearby same-faction) allies when a threat is spotted or attacks,
	// so Police/Cultists fight together and Cataphiles warn their group to hide.
	public static void BroadcastThreatToSquad(NoiseInvestigator caller, Node3D threat, Vector3 threatPos, float assistRange = 22.0f)
	{
		if (caller == null || caller.Faction == NpcFaction.None)
			return;

		double now = Time.GetTicksMsec() * 0.001;
		NpcSquad callerSquad = GetSquad(caller.SquadId);
		if (callerSquad != null)
		{
			callerSquad.ActiveThreat = threat;
			callerSquad.ActiveThreatPos = threatPos;
			callerSquad.ThreatAlertUntilSeconds = now + 14.0;
		}

		float rangeSq = assistRange * assistRange;

		foreach (var kvp in Squads)
		{
			NpcSquad squad = kvp.Value;
			if (squad.Faction != caller.Faction)
				continue;

			// Cataphiles only coordinate with their own squad, not strangers from other Cataphile groups
			if (caller.Faction == NpcFaction.Cataphile && squad.SquadId != caller.SquadId)
				continue;

			squad.PruneDeadMembers();
			for (int i = 0; i < squad.Members.Count; i++)
			{
				NoiseInvestigator ally = squad.Members[i];
				if (ally == null || ally == caller || ally.IsDead)
					continue;

				bool sameSquad = squad.SquadId == caller.SquadId;
				float distSq = ally.GlobalPosition.DistanceSquaredTo(caller.GlobalPosition);
				if (!sameSquad && distSq > rangeSq)
					continue;

				ally.ReceiveFactionThreatAlert(caller, threat, threatPos);
			}
		}
	}

	public static NoiseInvestigator GetSquadLeader(int squadId)
	{
		return GetSquad(squadId)?.Leader;
	}
}
