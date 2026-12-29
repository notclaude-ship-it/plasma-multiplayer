using System;
using System.Collections.Generic;
using Steamworks;
using UnityEngine;

namespace Community;

// Solid mode physics: the host sends every articulation (root and joints),
// and pushes objects on behalf of the guests' characters
public partial class Multiplayer
{
	private const byte MsgJoints = 9;
	private const int JointsHeader = 38; // version, type, device, articulation, root position and rotation

	private struct JointTarget
	{
		public Vector3 position;
		public Quaternion rotation;
		public float[] joints;
		public float time;
	}

	private readonly Dictionary<(int, int), JointTarget> _jointTargets = new Dictionary<(int, int), JointTarget>();
	private readonly Dictionary<ulong, (Vector3 position, float time, Vector3 velocity)> _pushers = new Dictionary<ulong, (Vector3, float, Vector3)>();
	private readonly List<float> _joints = new List<float>();
	private readonly Collider[] _touched = new Collider[64];
	private readonly HashSet<ArticulationBody> _pushed = new HashSet<ArticulationBody>();

	// same order on every PC: the devices are built from the same data
	private static List<ArticulationBody> Roots(Device device)
	{
		List<ArticulationBody> roots = new List<ArticulationBody>();
		foreach (ComponentHandler component in device.allComponents)
		{
			foreach (SubComponentHandler sub in component.allSubComponents)
			{
				ArticulationBody body = sub.articulationBody;
				if (body != null && body.gameObject.activeInHierarchy && body.isRoot && !roots.Contains(body)) roots.Add(body);
			}
		}
		return roots;
	}

	private void SendJoints()
	{
		foreach (Device device in Controllers.worldController.devices)
		{
			if (device == null || device.guid < 0 || device.isLoading || !device.isSolid) continue;
			List<ArticulationBody> roots = Roots(device);
			for (int i = 0; i < roots.Count; i++)
			{
				ArticulationBody body = roots[i];
				_joints.Clear();
				body.GetJointPositions(_joints);
				// the first root without joints is already covered by the device pose
				if ((i == 0 && _joints.Count == 0) || body.IsSleeping()) continue;
				Vector3 p = body.transform.position;
				Quaternion r = body.transform.rotation;
				byte[] data = new byte[JointsHeader + _joints.Count * 4];
				data[0] = Version;
				data[1] = MsgJoints;
				Buffer.BlockCopy(new int[] { device.guid, i }, 0, data, 2, 8);
				Buffer.BlockCopy(new float[] { p.x, p.y, p.z, r.x, r.y, r.z, r.w }, 0, data, 10, 28);
				Buffer.BlockCopy(_joints.ToArray(), 0, data, JointsHeader, _joints.Count * 4);
				SendUnreliable(data);
			}
		}
	}

	private void ApplyJoints(byte[] data)
	{
		if (LocalCharacter() == null || _expectedWorld == null || _changes.Count > 0) return;
		if (Controllers.worldController.worldMetaData.filename != _expectedWorld) return;
		if (data.Length < JointsHeader || (data.Length - JointsHeader) % 4 != 0) return;
		int[] id = new int[2];
		float[] v = new float[7];
		float[] joints = new float[(data.Length - JointsHeader) / 4];
		Buffer.BlockCopy(data, 2, id, 0, 8);
		Buffer.BlockCopy(data, 10, v, 0, 28);
		Buffer.BlockCopy(data, JointsHeader, joints, 0, joints.Length * 4);
		if (Array.Exists(v, Invalid) || Array.Exists(joints, Invalid)) return;
		_jointTargets[(id[0], id[1])] = new JointTarget { position = new Vector3(v[0], v[1], v[2]), rotation = new Quaternion(v[3], v[4], v[5], v[6]), joints = joints, time = Time.unscaledTime };
		if (!_held.TryGetValue(id[0], out var parts)) _held[id[0]] = parts = new Dictionary<int, float[]>();
		parts[id[1]] = joints;
	}

	private static bool Invalid(float f) => float.IsNaN(f) || float.IsInfinity(f);

	private void SimulateRemotePhysics()
	{
		if (!_lobby.IsValid()) return;
		if (SteamMatchmaking.GetLobbyOwner(_lobby) == SteamUser.GetSteamID())
		{
			ExpireUses();
			ExpireDocks();
			UpdateMounts();
			PushForGuests();
		}
		else FollowJoints();
	}

	private void FollowJoints()
	{
		if (_jointTargets.Count == 0) return;
		float blend = 1f - Mathf.Exp(-15f * Time.fixedDeltaTime);
		foreach ((int, int) key in new List<(int, int)>(_jointTargets.Keys))
		{
			JointTarget target = _jointTargets[key];
			Device device = FindDevice(key.Item1);
			if (Time.unscaledTime - target.time > 0.5f || device == null || device.isLoading || !device.isSolid || HeldLocally(key.Item1))
			{
				_jointTargets.Remove(key);
				continue;
			}
			List<ArticulationBody> roots = Roots(device);
			if (key.Item2 < 0 || key.Item2 >= roots.Count) continue;
			ArticulationBody body = roots[key.Item2];
			// the main root follows the device pose (see FixedUpdate)
			if (key.Item2 > 0 && !body.immovable) body.TeleportRoot(Vector3.Lerp(body.transform.position, target.position, blend), Quaternion.Slerp(body.transform.rotation, target.rotation, blend));
			_joints.Clear();
			body.GetJointPositions(_joints);
			if (_joints.Count == 0 || _joints.Count != target.joints.Length) continue;
			bool moved = false;
			for (int i = 0; i < _joints.Count; i++)
			{
				float gap = Mathf.Abs(target.joints[i] - _joints[i]);
				if (gap < 0.005f) continue;
				moved = true;
				_joints[i] = gap > 1f ? target.joints[i] : Mathf.Lerp(_joints[i], target.joints[i], blend);
			}
			if (!moved) continue;
			body.SetJointPositions(_joints);
			body.WakeUp();
		}
	}

	// a bounded force instead of a collider on the remote model, which would have infinite mass
	private void PushForGuests()
	{
		CapsuleCollider capsule = LocalCharacter().GetComponentInChildren<CapsuleCollider>();
		if (capsule == null) return;
		float radius = capsule.bounds.extents.x;
		float half = Mathf.Max(0f, capsule.bounds.extents.y - radius);
		Vector3 offset = capsule.bounds.center - LocalCharacter().position;
		foreach (KeyValuePair<ulong, Remote> pair in _remotes)
		{
			Vector3 position = pair.Value.target;
			float time = pair.Value.lastSeen;
			if (!_pushers.TryGetValue(pair.Key, out var last)) last = (position, time, Vector3.zero);
			if (time > last.time) last = (position, time, Vector3.ClampMagnitude((position - last.position) / Mathf.Max(time - last.time, 0.03f), 8f));
			_pushers[pair.Key] = last;
			if (Time.unscaledTime - time > 0.2f || last.velocity.sqrMagnitude < 0.04f) continue;
			Vector3 center = position + offset;
			int count = Physics.OverlapCapsuleNonAlloc(center + Vector3.up * half, center - Vector3.up * half, radius + 0.05f, _touched, ~0, QueryTriggerInteraction.Ignore);
			_pushed.Clear();
			for (int i = 0; i < count; i++)
			{
				ArticulationBody body = _touched[i].attachedArticulationBody;
				if (body == null || body.immovable || !_pushed.Add(body)) continue;
				Vector3 away = body.worldCenterOfMass - center;
				away.y = 0f;
				away.Normalize();
				float missing = Vector3.Dot(last.velocity - body.velocity, away);
				if (missing <= 0f) continue;
				body.AddForce(away * (missing * Mathf.Min(body.mass, 80f) * 8f));
				body.WakeUp();
			}
		}
	}
}
