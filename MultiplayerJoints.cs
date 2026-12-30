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
	private const int JointsHeader = 42; // version, type, device, articulation, root position and rotation, host time

	// values: root position (3), root rotation (4), then the joints
	private readonly Dictionary<(int, int), Track> _jointTracks = new Dictionary<(int, int), Track>();
	private readonly Dictionary<ulong, (Vector3 position, float time, Vector3 velocity)> _pushers = new Dictionary<ulong, (Vector3, float, Vector3)>();
	private readonly List<float> _joints = new List<float>();
	private readonly Collider[] _touched = new Collider[64];
	private readonly HashSet<ArticulationBody> _pushed = new HashSet<ArticulationBody>();
	private readonly Dictionary<(int, int), float> _awake = new Dictionary<(int, int), float>(); // host side: last time each root moved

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
				if (i == 0 && _joints.Count == 0) continue;
				// the channel is unreliable: repeat the final position for a second, or a lost packet leaves the guest off for good
				if (!body.IsSleeping()) _awake[(device.guid, i)] = Time.unscaledTime;
				else if (!_awake.TryGetValue((device.guid, i), out float awake) || Time.unscaledTime - awake > 1f) continue;
				Vector3 p = body.transform.position;
				Quaternion r = body.transform.rotation;
				byte[] data = new byte[JointsHeader + _joints.Count * 4];
				data[0] = Version;
				data[1] = MsgJoints;
				Buffer.BlockCopy(new int[] { device.guid, i }, 0, data, 2, 8);
				Buffer.BlockCopy(new float[] { p.x, p.y, p.z, r.x, r.y, r.z, r.w, Time.unscaledTime }, 0, data, 10, 32);
				Buffer.BlockCopy(_joints.ToArray(), 0, data, JointsHeader, _joints.Count * 4);
				SendUnreliable(data);
			}
		}
	}

	private void ApplyJoints(byte[] data)
	{
		if (LocalCharacter() == null || _expectedWorld == null) return;
		if (Controllers.worldController.worldMetaData.filename != _expectedWorld) return;
		if (data.Length < JointsHeader || (data.Length - JointsHeader) % 4 != 0) return;
		int[] id = new int[2];
		float[] v = new float[7 + (data.Length - JointsHeader) / 4];
		Buffer.BlockCopy(data, 2, id, 0, 8);
		Buffer.BlockCopy(data, 10, v, 0, 28);
		Buffer.BlockCopy(data, JointsHeader, v, 28, data.Length - JointsHeader);
		float time = BitConverter.ToSingle(data, 38);
		if (Invalid(time) || Array.Exists(v, Invalid)) return;
		SyncClock(time);
		if (!_jointTracks.TryGetValue((id[0], id[1]), out Track track)) _jointTracks[(id[0], id[1])] = track = new Track();
		track.Add(time, v);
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
		if (_jointTracks.Count == 0) return;
		float now = PlayTime;
		foreach ((int, int) key in new List<(int, int)>(_jointTracks.Keys))
		{
			Track track = _jointTracks[key];
			Device device = FindDevice(key.Item1);
			if (device == null || device.isLoading || !device.isSolid)
			{
				_jointTracks.Remove(key);
				_heldSpeeds.Remove(key);
				_held.Remove(key.Item1);
				continue;
			}
			// the track stays up to date for when we let go
			if (HeldLocally(key.Item1)) continue;
			track.Get(now, out float[] a, out float[] b, out float t, out float span);
			float[] joints = new float[b.Length - 7];
			float[] speeds = new float[joints.Length];
			for (int i = 0; i < joints.Length; i++)
			{
				joints[i] = Mathf.Lerp(a[7 + i], b[7 + i], t);
				if (span > 0f) speeds[i] = (b[7 + i] - a[7 + i]) / span;
			}
			// the drives get the same position and speed (see HoldJoints)
			if (!_held.TryGetValue(key.Item1, out var parts)) _held[key.Item1] = parts = new Dictionary<int, float[]>();
			parts[key.Item2] = joints;
			_heldSpeeds[key] = speeds;
			// the track is kept when the host stops sending: a joint at rest must stay where the host left it
			List<ArticulationBody> roots = Roots(device);
			if (key.Item2 < 0 || key.Item2 >= roots.Count) continue;
			ArticulationBody body = roots[key.Item2];
			// the main root follows the device pose (see FollowPoses)
			if (key.Item2 > 0 && !body.immovable) body.TeleportRoot(Vector3.Lerp(new Vector3(a[0], a[1], a[2]), new Vector3(b[0], b[1], b[2]), t), Quaternion.Slerp(new Quaternion(a[3], a[4], a[5], a[6]), new Quaternion(b[3], b[4], b[5], b[6]), t));
			_joints.Clear();
			body.GetJointPositions(_joints);
			if (_joints.Count == 0 || _joints.Count != joints.Length) continue;
			bool moved = false;
			for (int i = 0; i < joints.Length; i++) moved |= speeds[i] != 0f || Mathf.Abs(joints[i] - _joints[i]) > 0.005f;
			if (!moved) continue;
			_joints.Clear();
			_joints.AddRange(joints);
			body.SetJointPositions(_joints);
			_joints.Clear();
			_joints.AddRange(speeds);
			body.SetJointVelocities(_joints);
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
