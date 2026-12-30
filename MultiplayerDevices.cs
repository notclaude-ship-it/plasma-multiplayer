using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using Sirenix.Serialization;
using Steamworks;
using UnityEngine;

namespace Community;

// Step 3: the host sends devices that are created, removed or whose components change
public partial class Multiplayer
{
	private const byte MsgDevice = 3;
	private const byte MsgRemove = 4;
	private const int DeviceHeader = 35; // the last byte: the state

	private Dictionary<int, string> _known;
	private readonly Dictionary<int, string> _unstable = new Dictionary<int, string>();
	private readonly Queue<byte[]> _changes = new Queue<byte[]>();
	private string _expectedWorld;
	private bool _deviceBusy;
	private float _busySince;
	private int _sendRun;
	private readonly Queue<int> _toSend = new Queue<int>();
	private float _nextScan;
	private readonly HashSet<int> _adopt = new HashSet<int>(); // received, not to be sent back
	private string _settling;
	private readonly HashSet<int> _wantSolid = new HashSet<int>();
	private float _settledAt;

	private void ResetDeviceSync()
	{
		_known = null;
		ResetPaintSync();
		_unstable.Clear();
		_adopt.Clear();
		_wantSolid.Clear();
		_targets.Clear();
		ResetTracks();
		_loadWaitSince = 0f;
		_pushers.Clear();
		_sentPoses.Clear();
		_awake.Clear();
		_outbox.Clear();
		_inWorld.Clear();
		_toSend.Clear();
		_sendRun++;
		_uses.Clear();
		_using = null;
		_focused = null;
		_settling = null;
		_changes.Clear();
		_expectedWorld = null;
		_deviceBusy = false;
	}

	// state, components and sizes; in wireframe also positions (when solid, physics changes them)
	private static string Signature(Device device)
	{
		List<string> parts = new List<string>();
		foreach (AgentId id in device.allAgentIds) parts.Add("a" + id.guid);
		ComponentHandler root = device.rootComponent;
		if (root != null)
		{
			bool wireframe = !device.isSolid;
			Quaternion inverse = Quaternion.Inverse(root.liveRotation);
			if (wireframe) parts.Add("r" + Round(root.livePosition, 20f) + Round(root.liveRotation.eulerAngles, 1f));
			// settings, code and wiring: compared in wireframe only, the program can change them when solid
			if (wireframe)
			{
				foreach (Agent agent in device.agents) parts.Add("s" + agent.agentId.guid + ":" + StorageHash(agent));
			}
			foreach (ComponentHandler component in device.allComponents)
			{
				string part = wireframe ? "c" + Round(component.scale, 100f) : "c";
				// physics and sound settings, edited in wireframe
				if (wireframe) part += (int)component.massCategory + "," + component.massMultiplier + "," + component.bounciness + "," + component.dynamicFriction + "," + component.staticFriction + "," + component.audioVolume + ";";
				if (wireframe) part += Round(inverse * (component.livePosition - root.livePosition), 50f) + Round((inverse * component.liveRotation).eulerAngles, 1f);
				parts.Add(part);
			}
		}
		if (!device.isSolid) parts.Add("n" + device.displayName + "," + device.shouldShowTreeLines + "," + device.continuousCollision + "," + device.linearDrag + "," + device.angularDrag);
		parts.Sort();
		parts.Add((device.userLocked ? "L" : "") + (device.kinematicBase ? "K" : ""));
		return (int)device.state + "|" + string.Join(";", parts);
	}

	private static uint StorageHash(Agent agent)
	{
		try
		{
			uint hash = 2166136261u;
			foreach (byte b in SerializationUtility.SerializeValue(agent.ComposePermanentStorage(), DataFormat.Binary)) hash = unchecked((hash ^ b) * 16777619u);
			return hash;
		}
		catch (Exception e)
		{
			Debug.LogException(e);
			return 0;
		}
	}

	private static string Round(Vector3 v, float steps)
	{
		return Mathf.RoundToInt(v.x * steps) + "," + Mathf.RoundToInt(v.y * steps) + "," + Mathf.RoundToInt(v.z * steps) + ";";
	}

	// a received device is rebuilt in wireframe: make it solid if it was on the sender's side
	private void RestoreSolid()
	{
		foreach (int guid in new List<int>(_wantSolid))
		{
			Device device = FindDevice(guid);
			if (device == null || device.isLoading || device.rootComponent == null) continue;
			_wantSolid.Remove(guid);
			if (!device.isSolid) device.ToggleState(device.rootComponent, quietly: true);
		}
	}

	private static Dictionary<int, string> Snapshot()
	{
		Dictionary<int, string> result = new Dictionary<int, string>();
		foreach (Device device in Controllers.worldController.devices)
		{
			if (device != null && device.guid >= 0) result[device.guid] = Signature(device);
		}
		return result;
	}

	private static Device FindDevice(int guid)
	{
		Device device = Controllers.worldController.GetDeviceWithGuid(guid);
		return device == null ? null : device; // also covers a device Unity has destroyed
	}

	private void SyncDevices()
	{
		if (LocalCharacter() == null)
		{
			// a world is loading: the old reference is no longer valid
			if (Controllers.worldController != null && Controllers.worldController.isLoadingWorld) _known = null;
			return;
		}
		if (IsHost())
		{
			ApplyChanges();
			ScanDevices();
			SendPoses();
			SyncPaint();
			return;
		}
		if (_expectedWorld == null || Controllers.worldController.worldMetaData.filename != _expectedWorld) return;
		HookGrab();
		SendGrab();
		SendHeld();
		SendDock();
		SendMount();
		if (_known == null) TakeBaseline();
		else
		{
			ApplyChanges();
			ScanDevices();
			SyncPaint();
		}
	}

	private bool IsHost()
	{
		return SteamMatchmaking.GetLobbyOwner(_lobby).m_SteamID == SteamUser.GetSteamID().m_SteamID;
	}

	// wait until the received world has stopped changing for 5 s before watching local changes
	private void TakeBaseline()
	{
		if (Time.unscaledTime < _nextScan) return;
		_nextScan = Time.unscaledTime + 1f;
		Controllers.worldController.UseIdBlock(_idBlock);
		foreach (Device device in Controllers.worldController.devices)
		{
			if (device != null && device.isLoading)
			{
				_settling = null;
				return;
			}
		}
		Dictionary<int, string> now = Snapshot();
		List<string> parts = new List<string>();
		foreach (KeyValuePair<int, string> pair in now) parts.Add(pair.Key + ":" + pair.Value);
		parts.Sort();
		string state = string.Join(";", parts);
		if (state != _settling)
		{
			_settling = state;
			_settledAt = Time.unscaledTime + 5f;
		}
		else if (Time.unscaledTime >= _settledAt)
		{
			// what we built while waiting is not in the host's world: leave it out so that it gets sent
			foreach (int guid in new List<int>(now.Keys)) if (_idBlock > 0 && guid / IdBlocks.Size == _idBlock) now.Remove(guid);
			_known = now;
			Debug.Log("[MP] local sync active");
		}
	}

	private void ScanDevices()
	{
		if (_deviceBusy && Time.unscaledTime - _busySince > 15f)
		{
			// the save of this device failed: carry on with the next ones, it goes out again when it changes
			Debug.LogWarning("[MP] a device could not be saved, skipped");
			StartCoroutine(SendDevices());
		}
		if (_known == null || _deviceBusy || Time.unscaledTime < _nextScan) return;
		_nextScan = Time.unscaledTime + 1f;
		RestoreSolid();
		Dictionary<int, string> now = Snapshot();
		foreach (int guid in new List<int>(_known.Keys))
		{
			if (now.ContainsKey(guid) || _adopt.Contains(guid)) continue;
			byte[] data = new byte[DeviceHeader];
			data[0] = Version;
			data[1] = MsgRemove;
			Buffer.BlockCopy(BitConverter.GetBytes(guid), 0, data, 2, 4);
			Publish(data);
			_known.Remove(guid);
		}
		foreach (KeyValuePair<int, string> pair in now)
		{
			if (pair.Key == _wornGuid || WornByGuest(pair.Key) || (_known.TryGetValue(pair.Key, out string old) && old == pair.Value)) continue;
			Device current = FindDevice(pair.Key);
			if (current == null || current.isLoading) continue;
			// wait for two identical passes before sending
			if (!_unstable.TryGetValue(pair.Key, out string seen) || seen != pair.Value)
			{
				_unstable[pair.Key] = pair.Value;
				continue;
			}
			_unstable.Remove(pair.Key);
			_known.TryGetValue(pair.Key, out string before);
			_known[pair.Key] = pair.Value;
			if (_adopt.Remove(pair.Key)) continue;
			LogDifference(pair.Key, before, pair.Value);
			_toSend.Enqueue(pair.Key);
		}
		if (_toSend.Count > 0) StartCoroutine(SendDevices());
	}

	private IEnumerator SendDevices()
	{
		int run = ++_sendRun;
		_deviceBusy = true;
		_busySince = Time.unscaledTime;
		while (run == _sendRun && _toSend.Count > 0)
		{
			_busySince = Time.unscaledTime;
			int guid = _toSend.Dequeue();
			// replaced by someone else's version in the meantime
			if (_adopt.Contains(guid)) continue;
			yield return SendDevice(guid);
		}
		if (run == _sendRun) _deviceBusy = false;
	}

	// why a device is about to be sent again (each send rebuilds it on the other side)
	private static void LogDifference(int guid, string before, string after)
	{
		if (before == null)
		{
			Debug.Log("[MP] device " + guid + " is new");
			return;
		}
		List<string> removed = new List<string>(before.Split(';', '|'));
		List<string> added = new List<string>();
		foreach (string part in after.Split(';', '|')) if (!removed.Remove(part)) added.Add(part);
		Debug.Log("[MP] device " + guid + " changed: -[" + string.Join(" ", removed) + "] +[" + string.Join(" ", added) + "]");
	}

	private void Broadcast(byte[] data)
	{
		foreach (ulong id in _members) SendReliable(id, data);
	}

	private void Publish(byte[] data)
	{
		if (IsHost()) Broadcast(data);
		else SendReliable(SteamMatchmaking.GetLobbyOwner(_lobby).m_SteamID, data);
	}

	private IEnumerator SendDevice(int guid)
	{
		Device device = FindDevice(guid);
		if (device == null || device.rootComponent == null) yield break;
		int load = worldLoads;
		SerializedDevice serialized = new SerializedDevice();
		yield return GlobalControllers.storageHelperController.SaveDeviceForUndoCoroutine(device, serialized, 0f, 0f);
		// _known is cleared when the host changes world: this device belongs to the previous one
		if (load != worldLoads || _known == null || device == null || device.rootComponent == null) yield break;
		MemoryStream packed = new MemoryStream();
		byte[] body = SerializationUtility.SerializeValue(serialized, DataFormat.Binary);
		using (GZipStream zip = new GZipStream(packed, CompressionMode.Compress)) zip.Write(body, 0, body.Length);
		byte[] bytes = packed.ToArray();
		if (DeviceHeader + bytes.Length > Parts.MaxTotal)
		{
			Debug.LogWarning("[MP] device too large to send: " + bytes.Length);
			yield break;
		}
		Vector3 p = device.rootComponent.livePosition;
		Quaternion r = device.rootComponent.liveRotation;
		byte[] data = new byte[DeviceHeader + bytes.Length];
		data[0] = Version;
		data[1] = MsgDevice;
		data[34] = (byte)device.state;
		Buffer.BlockCopy(BitConverter.GetBytes(guid), 0, data, 2, 4);
		Buffer.BlockCopy(new float[] { p.x, p.y, p.z, r.x, r.y, r.z, r.w }, 0, data, 6, 28);
		Buffer.BlockCopy(bytes, 0, data, DeviceHeader, bytes.Length);
		Publish(data);
		Debug.Log("[MP] device sent " + guid);
	}

	private float _loadWaitSince;

	// changes received during the transfer wait until the host's world is loaded
	private void ApplyChanges()
	{
		if (_changes.Count == 0) return;
		byte[] data = _changes.Peek();
		int guid = BitConverter.ToInt32(data, 2);
		Device existing = FindDevice(guid);
		_unstable.Remove(guid);
		_known?.Remove(guid);
		if (data[1] == MsgDevice) _adopt.Add(guid);
		else _adopt.Remove(guid);
		if (existing != null)
		{
			// removing a device that is still being built breaks its loading coroutine: wait for it,
			// but not forever in case the loading failed and left it flagged
			if (existing.isLoading)
			{
				if (_loadWaitSince == 0f) _loadWaitSince = Time.unscaledTime;
				if (Time.unscaledTime - _loadWaitSince < 10f) return;
			}
			_loadWaitSince = 0f;
			// not while the player is manipulating something
			if (Input.GetMouseButton(0) || Input.GetMouseButton(1)) return;
			// free cursor: an editor or menu is open, it may be targeting this device
			if (Cursor.lockState != CursorLockMode.Locked) return;
			// same for a device we are wearing
			if (Controllers.worldController.isDeviceMounted && Controllers.worldController.mountedComponent.device == existing)
			{
				Controllers.worldController.shouldUnmountDevice = true;
				return;
			}
			// leave a docking station before its device is replaced under our feet
			if (Controllers.worldController.isPlayerDocked && Controllers.worldController.dockedComponent.device == existing)
			{
				Controllers.worldController.shouldPlayerUndock = true;
				return;
			}
			Controllers.worldController.ForgetTarget(existing);
			// a replacement takes two frames: removal, then rebuild
			Controllers.worldController.RemoveDevice(existing, immediate: false, animated: false);
			if (data[1] == MsgRemove) _changes.Dequeue();
			return;
		}
		_changes.Dequeue();
		if (data[1] != MsgDevice) return;
		try
		{
			byte[] body;
			using (GZipStream zip = new GZipStream(new MemoryStream(data, DeviceHeader, data.Length - DeviceHeader), CompressionMode.Decompress)) body = Changes.ReadAll(zip, MaxWorldSize * 4);
			SerializedDevice serialized = SerializationUtility.DeserializeValue<SerializedDevice>(body, DataFormat.Binary);
			float[] v = new float[7];
			Buffer.BlockCopy(data, 6, v, 0, 28);
			Controllers.worldController.BuildDeviceFromUndoStack(serialized, new Vector3(v[0], v[1], v[2]), new Quaternion(v[3], v[4], v[5], v[6]));
			if (data[34] == (byte)Device.State.Solid) _wantSolid.Add(guid);
			else _wantSolid.Remove(guid);
			Debug.Log("[MP] device received " + guid);
		}
		catch (Exception e)
		{
			Debug.LogException(e);
		}
	}
}
