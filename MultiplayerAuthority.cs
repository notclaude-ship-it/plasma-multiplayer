using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace Community;

// The guest runs its own copy of the programs: it must not create devices on its own, or they are sent
// to the host as duplicates overlapping the originals. The host does it and sends the result.
public partial class Multiplayer
{
	private bool FollowsHost => _lobby.IsValid() && !IsHost() && _expectedWorld != null && Controllers.worldController.worldMetaData.filename == _expectedWorld;

	internal static class AuthorityPatches
	{
		[HarmonyPrefix, HarmonyPatch(typeof(WorldController), "SeparatorsTick")]
		private static bool Separate(List<ComponentHandler> ____separatorsNeedingExecution)
		{
			if (Instance == null || !Instance.FollowsHost) return true;
			if (____separatorsNeedingExecution.Count > 0) Debug.Log("[MP] separator left to the host");
			____separatorsNeedingExecution.Clear();
			return false;
		}

		// same for component spawners: the host runs the same command and sends what it spawned
		[HarmonyPrefix, HarmonyPatch(typeof(ComponentSpawnerDriver), "RunCommand")]
		private static bool Spawn() => Instance == null || !Instance.FollowsHost;

		// tells where a device created on the guest comes from
		[HarmonyPostfix, HarmonyPatch(typeof(WorldController), "InstantiateDevice")]
		private static void Created(int guid)
		{
			if (Instance != null && Instance.FollowsHost) Debug.Log("[MP] device created here " + guid + "\n" + StackTraceUtility.ExtractStackTrace());
		}
	}
}
