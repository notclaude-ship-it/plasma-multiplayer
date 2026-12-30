using System.Collections.Generic;
using HarmonyLib;
using Steamworks;
using UnityEngine;

namespace Community;

// The guest runs its own copy of the drivers, which still holds the old commands: it would pull a
// joint back while the sync pushes it forward. The last position sent by the host becomes the command.
public partial class Multiplayer
{
	// kept after the host stops sending (joint at rest), unlike _jointTracks
	private readonly Dictionary<int, Dictionary<int, float[]>> _held = new Dictionary<int, Dictionary<int, float[]>>();
	private readonly Dictionary<(int, int), float[]> _heldSpeeds = new Dictionary<(int, int), float[]>();
	private readonly List<int> _dofStarts = new List<int>();

	private void HoldJoints(Device device)
	{
		if (!_lobby.IsValid() || IsHost() || device == null || !_held.TryGetValue(device.guid, out var parts)) return;
		if (device.isLoading || !device.isSolid)
		{
			_held.Remove(device.guid);
			return;
		}
		// we command this one ourselves
		if (HeldLocally(device.guid)) return;
		List<ArticulationBody> roots = Roots(device);
		foreach (KeyValuePair<int, float[]> part in parts)
		{
			if (part.Key < 0 || part.Key >= roots.Count) continue;
			ArticulationBody root = roots[part.Key];
			root.GetDofStartIndices(_dofStarts);
			foreach (ArticulationBody body in root.GetComponentsInChildren<ArticulationBody>())
			{
				if (body.isRoot || body.dofCount != 1 || body.index >= _dofStarts.Count) continue;
				int at = _dofStarts[body.index];
				if (at >= part.Value.Length) continue;
				ArticulationDrive drive = body.xDrive;
				drive.target = body.jointType == ArticulationJointType.PrismaticJoint ? part.Value[at] : part.Value[at] * Mathf.Rad2Deg;
				float speed = _heldSpeeds.TryGetValue((device.guid, part.Key), out float[] speeds) && at < speeds.Length ? speeds[at] : 0f;
				// speed driven joints (extenders, motors) ignore the target: close the gap with the speed instead,
				// or the guest's own driver keeps pushing toward its old command
				if (drive.stiffness <= 0f)
				{
					float gap = part.Value[at] - body.jointPosition[0];
					speed += Mathf.Clamp(gap * 10f, -10f, 10f);
					if (Mathf.Abs(gap) > 0.002f) body.WakeUp();
				}
				drive.targetVelocity = body.jointType == ArticulationJointType.PrismaticJoint ? speed : speed * Mathf.Rad2Deg;
				body.xDrive = drive;
			}
		}
	}

	internal static class HoldPatches
	{
		// after the drivers have written their commands, before the physics step
		[HarmonyPostfix, HarmonyPatch(typeof(Device), "PrePhysicsTick")]
		private static void Hold(Device __instance)
		{
			if (Instance != null) Instance.HoldJoints(__instance);
		}
	}
}
