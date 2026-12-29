using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Sirenix.Serialization;
using Steamworks;
using UnityEngine;

namespace Community;

// Step 2: the host sends its world to those who join
public partial class Multiplayer
{
	private const int WorldChannel = 11;
	private const byte MsgRequest = 1;
	private const byte MsgChunk = 2;
	private const int Header = 10;
	private const int ChunkSize = 128 * 1024;
	private const int MaxWorldSize = 64 * 1024 * 1024;
	private const int ReliableFlag = 8;

	private readonly HashSet<ulong> _sending = new HashSet<ulong>();
	private bool _wantWorld;
	private float _nextRequest;
	private byte[] _incoming;
	private int _received;
	private string _worldStatus = "";

	private void ResetWorldSync()
	{
		StopAllCoroutines();
		_sending.Clear();
		_wantWorld = false;
		_incoming = null;
		_received = 0;
		_worldStatus = "";
		_seenLoad = worldLoads;
		_announce = false;
		ResetDeviceSync();
	}

	private void SyncWorld()
	{
		ulong owner = SteamMatchmaking.GetLobbyOwner(_lobby).m_SteamID;
		WatchWorld();
		if (_wantWorld && LocalCharacter() != null && Time.unscaledTime >= _nextRequest)
		{
			_nextRequest = Time.unscaledTime + 10f;
			_incoming = null;
			_received = 0;
			_changes.Clear();
			_expectedWorld = null;
			_worldStatus = "Requesting world...";
			SendReliable(owner, new byte[] { Version, MsgRequest });
		}
		int count = SteamNetworkingMessages.ReceiveMessagesOnChannel(WorldChannel, _inbox, _inbox.Length);
		for (int i = 0; i < count; i++)
		{
			SteamNetworkingMessage_t message = Marshal.PtrToStructure<SteamNetworkingMessage_t>(_inbox[i]);
			ulong sender = message.m_identityPeer.GetSteamID64();
			byte[] data = null;
			if (message.m_cbSize >= 2 && message.m_cbSize <= Header + ChunkSize && _members.Contains(sender))
			{
				data = new byte[message.m_cbSize];
				Marshal.Copy(message.m_pData, data, 0, data.Length);
			}
			SteamNetworkingMessage_t.Release(_inbox[i]);
			if (data == null || data[0] != Version) continue;
			if (data[1] == MsgRequest && owner == SteamUser.GetSteamID().m_SteamID)
			{
				if (LocalCharacter() != null && !WorldChanging && _sending.Add(sender)) StartCoroutine(SendWorld(sender));
			}
			else if (data[1] == MsgNewWorld && sender == owner && owner != SteamUser.GetSteamID().m_SteamID)
			{
				OnNewWorld();
			}
			else if ((data[1] == MsgDevice || data[1] == MsgRemove) && data.Length >= DeviceHeader && (owner == SteamUser.GetSteamID().m_SteamID ? _members.Contains(sender) : sender == owner))
			{
				// the host relays to the other guests
				if (owner == SteamUser.GetSteamID().m_SteamID)
				{
					foreach (ulong id in _members) if (id != sender) SendReliable(id, data);
				}
				_changes.Enqueue(data);
			}
			else if (data[1] == MsgPaint && data.Length == PaintSize && (owner == SteamUser.GetSteamID().m_SteamID ? _members.Contains(sender) : sender == owner))
			{
				if (owner == SteamUser.GetSteamID().m_SteamID)
				{
					foreach (ulong id in _members) if (id != sender) SendReliable(id, data);
				}
				_paintChanges.Enqueue(data);
			}
			else if (data[1] == MsgInteract && data.Length == InteractSize && owner == SteamUser.GetSteamID().m_SteamID && _members.Contains(sender))
			{
				ApplyInteract(sender, data);
			}
			else if (data[1] == MsgJoints && sender == owner && owner != SteamUser.GetSteamID().m_SteamID)
			{
				ApplyJoints(data);
			}
			else if (data[1] == MsgPose && sender == owner && owner != SteamUser.GetSteamID().m_SteamID)
			{
				ApplyPoses(data);
			}
			else if (data[1] == MsgDock && data.Length == DockSize && (owner == SteamUser.GetSteamID().m_SteamID ? _members.Contains(sender) : sender == owner))
			{
				ApplyDock(sender, data);
			}
			else if (data[1] == MsgMount && (data.Length == MountSize || data.Length == MountOrderSize) && (owner == SteamUser.GetSteamID().m_SteamID ? _members.Contains(sender) : sender == owner))
			{
				ApplyMount(sender, data);
			}
			else if (data[1] == MsgGrab && data.Length == GrabSize && owner == SteamUser.GetSteamID().m_SteamID && _members.Contains(sender))
			{
				ApplyGrab(data);
			}
			else if (data[1] == MsgChunk && sender == owner && _wantWorld && data.Length > Header)
			{
				ReceiveChunk(data);
			}
		}
	}

	private static EResult SendReliable(ulong id, byte[] data)
	{
		SteamNetworkingIdentity target = default(SteamNetworkingIdentity);
		target.SetSteamID64(id);
		GCHandle handle = GCHandle.Alloc(data, GCHandleType.Pinned);
		EResult result = SteamNetworkingMessages.SendMessageToUser(ref target, handle.AddrOfPinnedObject(), (uint)data.Length, ReliableFlag, WorldChannel);
		handle.Free();
		return result;
	}

	private IEnumerator SendWorld(ulong id)
	{
		int load = worldLoads;
		StorageHelperController storage = GlobalControllers.storageHelperController;
		SerializedWorld world = new SerializedWorld();
		if (_known == null) _known = Snapshot();
		storage.SaveWorldToRamAsync(world);
		float deadline = Time.unscaledTime + 60f;
		while (!storage.worldSerialized && Time.unscaledTime < deadline) yield return null;
		if (!storage.worldSerialized || load != worldLoads)
		{
			Debug.LogWarning("[MP] world serialization took too long");
			_sending.Remove(id);
			yield break;
		}
		byte[] meta = SerializationUtility.SerializeValue(Controllers.worldController.worldMetaData, DataFormat.Binary);
		byte[] body = SerializationUtility.SerializeValue(world, DataFormat.Binary);
		MemoryStream packed = new MemoryStream();
		using (BinaryWriter writer = new BinaryWriter(new GZipStream(packed, CompressionMode.Compress)))
		{
			writer.Write(meta.Length);
			writer.Write(meta);
			writer.Write(body.Length);
			writer.Write(body);
		}
		byte[] all = packed.ToArray();
		Debug.Log("[MP] sending world: " + all.Length + " bytes");
		int offset = 0;
		deadline = Time.unscaledTime + 30f;
		while (offset < all.Length && _members.Contains(id) && load == worldLoads && Time.unscaledTime < deadline)
		{
			int size = Math.Min(ChunkSize, all.Length - offset);
			byte[] data = new byte[Header + size];
			data[0] = Version;
			data[1] = MsgChunk;
			Buffer.BlockCopy(BitConverter.GetBytes(all.Length), 0, data, 2, 4);
			Buffer.BlockCopy(BitConverter.GetBytes(offset), 0, data, 6, 4);
			Buffer.BlockCopy(all, offset, data, Header, size);
			if (SendReliable(id, data) == EResult.k_EResultOK)
			{
				offset += size;
				deadline = Time.unscaledTime + 30f;
			}
			yield return null;
		}
		_sending.Remove(id);
	}

	private void ReceiveChunk(byte[] data)
	{
		int total = BitConverter.ToInt32(data, 2);
		int offset = BitConverter.ToInt32(data, 6);
		if (offset == 0 && total > 0 && total <= MaxWorldSize)
		{
			_incoming = new byte[total];
			_received = 0;
		}
		int size = data.Length - Header;
		if (_incoming == null || total != _incoming.Length || offset != _received || size > total - offset) return;
		Buffer.BlockCopy(data, Header, _incoming, offset, size);
		_received += size;
		_nextRequest = Time.unscaledTime + 30f;
		_loadingSince = Time.unscaledTime;
		_worldStatus = "Receiving world " + (100L * _received / total) + "%";
		if (_received == total) LoadReceivedWorld();
	}

	// written to the temporary cache: the player's saves are not touched
	private void LoadReceivedWorld()
	{
		_wantWorld = false;
		try
		{
			byte[] meta;
			byte[] body;
			using (BinaryReader reader = new BinaryReader(new GZipStream(new MemoryStream(_incoming), CompressionMode.Decompress)))
			{
				meta = ReadBlock(reader);
				body = ReadBlock(reader);
			}
			SerializedWorldMetaData metaData = SerializationUtility.DeserializeValue<SerializedWorldMetaData>(meta, DataFormat.Binary);
			string name = Guid.NewGuid().ToString();
			metaData.filename = name + ".world";
			metaData.isTemporary = true;
			metaData.isLocal = true;
			metaData.isStaged = false;
			metaData.publishedFileId = 0;
			File.WriteAllBytes(Path.Combine(Application.temporaryCachePath, name + ".world"), body);
			File.WriteAllBytes(Path.Combine(Application.temporaryCachePath, name + ".metadata"), SerializationUtility.SerializeValue(metaData, DataFormat.Binary));
			_expectedWorld = metaData.filename;
			_loadingSince = Time.unscaledTime;
			Community.Patches.receivedWorldToLoad = name;
			Controllers.worldController.deviceWantsToCreateWorld = true;
			Debug.Log("[MP] world received, load requested " + name);
			_worldStatus = "World received";
		}
		catch (Exception e)
		{
			Debug.LogException(e);
			_worldStatus = "Unreadable world";
		}
		_incoming = null;
	}

	private static byte[] ReadBlock(BinaryReader reader)
	{
		int length = reader.ReadInt32();
		if (length <= 0 || length > MaxWorldSize * 4) throw new InvalidDataException("invalid size");
		byte[] data = reader.ReadBytes(length);
		if (data.Length != length) throw new InvalidDataException("truncated world");
		return data;
	}
}
