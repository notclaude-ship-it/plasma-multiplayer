using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Steamworks;
using UnityEngine;

namespace Community;

// Step 4: the host sends the position and state (solid or wireframe) of its devices
public partial class Multiplayer
{
	private const byte MsgPose = 5;
	private const int PoseSize = 33; // guid, state, position, rotation
	private const int PosesPerPacket = 32;

	private const float PoseRefresh = 0.5f; // a device at rest is still sent this often
	private const float PoseTimeout = 2f; // several refreshes can be lost

	private float _nextPose;
	private readonly Dictionary<int, (Device device, Vector3 position, Quaternion rotation, Device.State state, float time)> _sentPoses = new Dictionary<int, (Device, Vector3, Quaternion, Device.State, float)>();

	// true if the guests need this pose now
	private bool PoseIsNews(Device device, Vector3 position, Quaternion rotation)
	{
		if (_sentPoses.TryGetValue(device.guid, out var last) && last.device == device && last.state == device.state && Time.unscaledTime - last.time < PoseRefresh
			&& (position - last.position).sqrMagnitude < 0.000001f && Quaternion.Angle(rotation, last.rotation) < 0.1f) return false;
		_sentPoses[device.guid] = (device, position, rotation, device.state, Time.unscaledTime);
		return true;
	}

	private void SendPoses()
	{
		if (_members.Count == 0 || Time.unscaledTime < _nextPose) return;
		_nextPose = Time.unscaledTime + 0.05f;
		MemoryStreamPoses packet = new MemoryStreamPoses();
		foreach (Device device in Controllers.worldController.devices)
		{
			if (device == null || device.guid < 0 || device.isLoading || device.rootComponent == null) continue;
			Vector3 p = device.rootComponent.livePosition;
			Quaternion r = device.rootComponent.liveRotation;
			if (!PoseIsNews(device, p, r)) continue;
			packet.data.AddRange(BitConverter.GetBytes(device.guid));
			packet.data.Add((byte)device.state);
			foreach (float f in new float[] { p.x, p.y, p.z, r.x, r.y, r.z, r.w }) packet.data.AddRange(BitConverter.GetBytes(f));
			if (++packet.count == PosesPerPacket)
			{
				SendUnreliable(packet.data.ToArray());
				packet = new MemoryStreamPoses();
			}
		}
		if (packet.count > 0) SendUnreliable(packet.data.ToArray());
		SendJoints();
	}

	private class MemoryStreamPoses
	{
		public readonly List<byte> data = new List<byte> { Version, MsgPose };
		public MemoryStreamPoses() => data.AddRange(BitConverter.GetBytes(Time.unscaledTime));
		public int count;
	}

	private void SendUnreliable(byte[] data)
	{
		GCHandle handle = GCHandle.Alloc(data, GCHandleType.Pinned);
		foreach (ulong id in _members)
		{
			SteamNetworkingIdentity target = default(SteamNetworkingIdentity);
			target.SetSteamID64(id);
			SteamNetworkingMessages.SendMessageToUser(ref target, handle.AddrOfPinnedObject(), (uint)data.Length, 0, WorldChannel);
		}
		handle.Free();
	}

	private void ApplyPoses(byte[] data)
	{
		if (LocalCharacter() == null || _expectedWorld == null) return;
		if (Controllers.worldController.worldMetaData.filename != _expectedWorld) return;
		float[] v = new float[7];
		if (data.Length < 6) return;
		float time = BitConverter.ToSingle(data, 2);
		if (Invalid(time)) return;
		SyncClock(time);
		for (int at = 6; at + PoseSize <= data.Length; at += PoseSize)
		{
			int guid = BitConverter.ToInt32(data, at);
			Device.State state = (Device.State)data[at + 4];
			Buffer.BlockCopy(data, at + 5, v, 0, 28);
			if (Array.Exists(v, f => float.IsNaN(f) || float.IsInfinity(f))) continue;
			Device device = FindDevice(guid);
			if (device == null || device.isLoading || device.rootComponent == null) continue;
			// state and wireframe go through MsgDevice
			if (device.state != state) continue;
			if (!device.isSolid || HeldLocally(guid)) continue;
			if (!_poseTracks.TryGetValue(guid, out Track track)) _poseTracks[guid] = track = new Track();
			track.Add(time, (float[])v.Clone());
		}
	}
}
