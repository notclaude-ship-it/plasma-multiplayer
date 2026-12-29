using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using Sirenix.Serialization;
using Steamworks;
using UnityEngine;

namespace Community;

// Etape 3 : l'hote envoie les appareils crees, supprimes ou dont les composants changent
public partial class Multiplayer
{
	private const byte MsgDevice = 3;
	private const byte MsgRemove = 4;
	private const int DeviceHeader = 35; // le dernier octet : l'etat

	private Dictionary<int, string> _known;
	private readonly Dictionary<int, string> _unstable = new Dictionary<int, string>();
	private readonly Queue<byte[]> _changes = new Queue<byte[]>();
	private string _expectedWorld;
	private bool _deviceBusy;
	private float _nextScan;
	private readonly HashSet<int> _adopt = new HashSet<int>(); // recus, a ne pas renvoyer
	private string _settling;
	private readonly HashSet<int> _wantSolid = new HashSet<int>();
	private float _settledAt;

	private void ResetDeviceSync()
	{
		_known = null;
		_unstable.Clear();
		_adopt.Clear();
		_wantSolid.Clear();
		_targets.Clear();
		_settling = null;
		_changes.Clear();
		_expectedWorld = null;
		_deviceBusy = false;
	}

	// etat, composants et tailles ; en fil de fer aussi les positions (en solide c'est la physique qui les change)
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
			// reglages, code et cablages : compares en fil de fer seulement, le programme peut les changer en solide
			if (wireframe)
			{
				foreach (Agent agent in device.agents) parts.Add("s" + agent.agentId.guid + ":" + StorageHash(agent));
			}
			foreach (ComponentHandler component in device.allComponents)
			{
				string part = "c" + Round(component.scale, 100f);
				if (wireframe) part += Round(inverse * (component.livePosition - root.livePosition), 50f) + Round((inverse * component.liveRotation).eulerAngles, 1f);
				parts.Add(part);
			}
		}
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

	// un appareil recu est reconstruit en fil de fer : on le solidifie s'il l'etait chez l'emetteur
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
		foreach (Device device in Controllers.worldController.devices)
		{
			if (device != null && device.guid == guid) return device;
		}
		return null;
	}

	private void SyncDevices()
	{
		if (LocalCharacter() == null)
		{
			// chargement d'un monde : l'ancienne reference ne vaut plus
			if (Controllers.worldController != null && Controllers.worldController.isLoadingWorld) _known = null;
			return;
		}
		if (IsHost())
		{
			ApplyChanges();
			ScanDevices();
			SendPoses();
			return;
		}
		if (_expectedWorld == null || Controllers.worldController.worldMetaData.filename != _expectedWorld) return;
		HookGrab();
		SendGrab();
		if (_known == null) TakeBaseline();
		else
		{
			ApplyChanges();
			ScanDevices();
		}
	}

	private bool IsHost()
	{
		return SteamMatchmaking.GetLobbyOwner(_lobby).m_SteamID == SteamUser.GetSteamID().m_SteamID;
	}

	// on attend que le monde recu ne bouge plus pendant 5 s avant de surveiller les changements locaux
	private void TakeBaseline()
	{
		if (Time.unscaledTime < _nextScan) return;
		_nextScan = Time.unscaledTime + 1f;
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
			_known = now;
			Controllers.worldController.ReserveDeviceIds((int)(SteamUser.GetSteamID().m_SteamID % 50));
			Debug.Log("[MP] synchro locale active");
		}
	}

	private void ScanDevices()
	{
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
			if (_known.TryGetValue(pair.Key, out string old) && old == pair.Value) continue;
			Device current = FindDevice(pair.Key);
			if (current == null || current.isLoading) continue;
			// on attend deux passages identiques avant d'envoyer
			if (!_unstable.TryGetValue(pair.Key, out string seen) || seen != pair.Value)
			{
				_unstable[pair.Key] = pair.Value;
				continue;
			}
			_unstable.Remove(pair.Key);
			_known[pair.Key] = pair.Value;
			if (_adopt.Remove(pair.Key)) continue;
			StartCoroutine(SendDevice(pair.Key));
			return;
		}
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
		_deviceBusy = true;
		int load = worldLoads;
		SerializedDevice serialized = new SerializedDevice();
		yield return GlobalControllers.storageHelperController.SaveDeviceForUndoCoroutine(device, serialized, 0f, 0f);
		_deviceBusy = false;
		if (load != worldLoads || device == null || device.rootComponent == null) yield break;
		MemoryStream packed = new MemoryStream();
		byte[] body = SerializationUtility.SerializeValue(serialized, DataFormat.Binary);
		using (GZipStream zip = new GZipStream(packed, CompressionMode.Compress)) zip.Write(body, 0, body.Length);
		byte[] bytes = packed.ToArray();
		if (bytes.Length > ChunkSize)
		{
			Debug.LogWarning("[MP] appareil trop gros pour etre envoye : " + bytes.Length);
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
		Debug.Log("[MP] appareil envoye " + guid);
	}

	// les changements recus pendant le transfert attendent que le monde de l'hote soit charge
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
			// pas pendant que le joueur manipule quelque chose
			if (Input.GetMouseButton(0) || Input.GetMouseButton(1)) return;
			// curseur libre : un editeur ou un menu est ouvert, il peut viser cet appareil
			if (Cursor.lockState != CursorLockMode.Locked) return;
			Controllers.worldController.ForgetTarget(existing);
			// un remplacement se fait en deux images : suppression puis reconstruction
			Controllers.worldController.RemoveDevice(existing, immediate: false, animated: false);
			if (data[1] == MsgRemove) _changes.Dequeue();
			return;
		}
		_changes.Dequeue();
		if (data[1] != MsgDevice) return;
		try
		{
			MemoryStream body = new MemoryStream();
			using (GZipStream zip = new GZipStream(new MemoryStream(data, DeviceHeader, data.Length - DeviceHeader), CompressionMode.Decompress)) zip.CopyTo(body);
			SerializedDevice serialized = SerializationUtility.DeserializeValue<SerializedDevice>(body.ToArray(), DataFormat.Binary);
			float[] v = new float[7];
			Buffer.BlockCopy(data, 6, v, 0, 28);
			Controllers.worldController.BuildDeviceFromUndoStack(serialized, new Vector3(v[0], v[1], v[2]), new Quaternion(v[3], v[4], v[5], v[6]));
			if (data[34] == (byte)Device.State.Solid) _wantSolid.Add(guid);
			else _wantSolid.Remove(guid);
			Debug.Log("[MP] appareil recu " + guid);
		}
		catch (Exception e)
		{
			Debug.LogException(e);
		}
	}
}
