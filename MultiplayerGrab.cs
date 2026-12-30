using System;
using Steamworks;
using UnityEngine;

namespace Community;

// Step 5: a guest holding a solid device sends its position to the host
public partial class Multiplayer
{
	private const byte MsgGrab = 6;
	private const int GrabSize = 59; // header, guid, position, rotation, velocities

	private bool _grabHooked;
	private int _grabbed = -1;
	private int _released = -1;
	private float _releaseAt;
	private float _ignoreUntil;
	private float _nextGrab;

	private void HookGrab()
	{
		if (_grabHooked) return;
		_grabHooked = true;
		WorldController.OnDeviceGrabbed += (guid, deviceName, agentName) => _grabbed = guid;
		WorldController.OnDeviceReleased += (guid, deviceName, agentName) =>
		{
			_grabbed = -1;
			_released = guid;
			// the throw only takes effect on the next physics step
			_releaseAt = Time.unscaledTime + 0.1f;
			_ignoreUntil = Time.unscaledTime + 0.6f;
		};
	}

	// true while the guest is controlling this device: host positions are ignored
	private bool HeldLocally(int guid)
	{
		return WornLocally(guid) || guid == _grabbed || (guid == _released && Time.unscaledTime < _ignoreUntil);
	}

	private void SendGrab()
	{
		bool final = _grabbed < 0 && _releaseAt > 0f && Time.unscaledTime >= _releaseAt;
		if (!final && (_grabbed < 0 || Time.unscaledTime < _nextGrab)) return;
		_nextGrab = Time.unscaledTime + 0.05f;
		int guid = final ? _released : _grabbed;
		if (final) _releaseAt = 0f;
		Device device = FindDevice(guid);
		if (device == null || !device.isSolid || device.kinematicBase || device.rootComponent == null) return;
		ArticulationBody body = device.rootComponent.baseSubComponent.articulationBody;
		if (body == null) return;
		Vector3 p = device.rootComponent.livePosition;
		Quaternion r = device.rootComponent.liveRotation;
		Vector3 v = body.velocity;
		Vector3 w = body.angularVelocity;
		byte[] data = new byte[GrabSize];
		data[0] = Version;
		data[1] = MsgGrab;
		Buffer.BlockCopy(BitConverter.GetBytes(guid), 0, data, 2, 4);
		Buffer.BlockCopy(new float[] { p.x, p.y, p.z, r.x, r.y, r.z, r.w, v.x, v.y, v.z, w.x, w.y, w.z }, 0, data, 6, 52);
		data[58] = (byte)(final ? 1 : 0);
		SendReliable(SteamMatchmaking.GetLobbyOwner(_lobby).m_SteamID, data);
	}

	private void ApplyGrab(byte[] data)
	{
		if (LocalCharacter() == null) return;
		float[] f = new float[13];
		Buffer.BlockCopy(data, 6, f, 0, 52);
		if (Array.Exists(f, x => float.IsNaN(x) || float.IsInfinity(x))) return;
		Device device = FindDevice(BitConverter.ToInt32(data, 2));
		if (device == null || device.isLoading || !device.isSolid || device.kinematicBase || device.guid == _grabbed || device.rootComponent == null) return;
		ArticulationBody body = device.rootComponent.baseSubComponent.articulationBody;
		if (body == null) return;
		if (data[58] == 0)
		{
			SetTarget(device.guid, new Vector3(f[0], f[1], f[2]), new Quaternion(f[3], f[4], f[5], f[6]), new Vector3(f[7], f[8], f[9]));
			return;
		}
		// released: exact position and velocity, so the throw is faithful
		_targets.Remove(device.guid);
		body.TeleportRoot(new Vector3(f[0], f[1], f[2]), new Quaternion(f[3], f[4], f[5], f[6]));
		body.velocity = new Vector3(f[7], f[8], f[9]);
		body.angularVelocity = new Vector3(f[10], f[11], f[12]);
		body.WakeUp();
	}
}
