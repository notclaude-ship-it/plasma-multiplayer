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
	private const int MaxMessage = Header + ChunkSize;
	private const int ReliableFlag = 8;
	private const byte MsgIds = 13; // block of device numbers given to the guest
	private const byte MsgPart = 14; // piece of a message too large for one packet

	private readonly Outbox _outbox = new Outbox((id, data) => TrySend(id, data) != EResult.k_EResultLimitExceeded);
	private readonly Parts _parts = new Parts();
	private readonly IdBlocks _blocks = new IdBlocks();
	private int _idBlock;
	private readonly HashSet<ulong> _sending = new HashSet<ulong>();
	private readonly List<ulong> _worldQueue = new List<ulong>();
	private bool _packing;
	// host side: guests that asked for the current world; what the others send is about the previous one
	private readonly HashSet<ulong> _inWorld = new HashSet<ulong>();
	private bool _wantWorld;
	private float _nextRequest;
	private byte[] _incoming;
	private int _received;
	private string _worldStatus = "";

	private void ResetWorldSync()
	{
		StopAllCoroutines();
		_sending.Clear();
		_worldQueue.Clear();
		_packing = false;
		_parts.Clear();
		_idBlock = 0;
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
			// changes already received are kept: the host may be sending the world since our first request
			_worldStatus = "Requesting world...";
			SendReliable(owner, new byte[] { Version, MsgRequest });
		}
		// empty the channel, or messages pile up faster than they are read when many joints move
		int count = _inbox.Length;
		for (int pass = 0; pass < 32 && count == _inbox.Length; pass++)
		{
			count = SteamNetworkingMessages.ReceiveMessagesOnChannel(WorldChannel, _inbox, _inbox.Length);
			for (int i = 0; i < count; i++)
			{
				SteamNetworkingMessage_t message = Marshal.PtrToStructure<SteamNetworkingMessage_t>(_inbox[i]);
				ulong sender = message.m_identityPeer.GetSteamID64();
				byte[] data = null;
				if (message.m_cbSize >= 2 && message.m_cbSize <= MaxMessage && _members.Contains(sender))
				{
					data = new byte[message.m_cbSize];
					Marshal.Copy(message.m_pData, data, 0, data.Length);
				}
				SteamNetworkingMessage_t.Release(_inbox[i]);
				if (data == null || data[0] != Version) continue;
				// an error in one message must not lose the ones behind it
				try
				{
					if (data[1] == MsgPart) data = _parts.Add(sender, data);
					if (data != null && data.Length >= 2 && data[0] == Version) HandleMessage(sender, owner, data);
				}
				catch (Exception e)
				{
					Debug.LogException(e);
				}
			}
		}
	}

	private void HandleMessage(ulong sender, ulong owner, byte[] data)
	{
		if (owner == SteamUser.GetSteamID().m_SteamID) HandleFromGuest(sender, data);
		else if (sender == owner) HandleFromHost(sender, data);
	}

	private void HandleFromGuest(ulong sender, byte[] data)
	{
		if (data[1] == MsgRequest)
		{
			if (LocalCharacter() == null || WorldChanging) return;
			_inWorld.Add(sender);
			if (!_sending.Add(sender)) return;
			_worldQueue.Add(sender);
			if (!_packing) StartCoroutine(SendWorlds());
			return;
		}
		if (!_inWorld.Contains(sender)) return;
		switch (data[1])
		{
			case MsgDevice:
			case MsgRemove:
				if (data.Length < DeviceHeader) return;
				Relay(sender, data);
				Changes.Enqueue(_changes, data);
				break;
			case MsgPaint:
				if (data.Length != PaintSize) return;
				Relay(sender, data);
				_paintChanges.Enqueue(data);
				break;
			case MsgInteract:
				if (data.Length == InteractSize) ApplyInteract(sender, data);
				break;
			case MsgDock:
				if (data.Length == DockSize) ApplyDock(sender, data);
				break;
			case MsgMount:
				if (data.Length == MountSize) ApplyMount(sender, data);
				break;
			case MsgGrab:
				if (data.Length == GrabSize) ApplyGrab(data);
				break;
		}
	}

	private void HandleFromHost(ulong sender, byte[] data)
	{
		switch (data[1])
		{
			case MsgNewWorld:
				OnNewWorld();
				break;
			case MsgIds:
				if (data.Length == 6) _idBlock = BitConverter.ToInt32(data, 2);
				break;
			case MsgChunk:
				if (_wantWorld && data.Length > Header) ReceiveChunk(data);
				break;
			case MsgDevice:
			case MsgRemove:
				if (data.Length >= DeviceHeader) Changes.Enqueue(_changes, data);
				break;
			case MsgPaint:
				if (data.Length == PaintSize) _paintChanges.Enqueue(data);
				break;
			case MsgJoints:
				ApplyJoints(data);
				break;
			case MsgPose:
				ApplyPoses(data);
				break;
			case MsgDock:
				if (data.Length == DockSize) ApplyDock(sender, data);
				break;
			case MsgMount:
				if (data.Length == MountOrderSize) ApplyMount(sender, data);
				break;
		}
	}

	// the host passes a guest's change on to the other guests
	private void Relay(ulong sender, byte[] data)
	{
		foreach (ulong id in _members) if (id != sender) SendReliable(id, data);
	}

	private void SendReliable(ulong id, byte[] data)
	{
		if (data.Length <= MaxMessage) _outbox.Send(id, data);
		else foreach (byte[] part in Parts.Split(Version, MsgPart, data, ChunkSize)) _outbox.Send(id, part);
	}

	// k_EResultLimitExceeded: Steam's buffer is full, try again; other failures: the connection is gone
	private static EResult TrySend(ulong id, byte[] data)
	{
		SteamNetworkingIdentity target = default(SteamNetworkingIdentity);
		target.SetSteamID64(id);
		GCHandle handle = GCHandle.Alloc(data, GCHandleType.Pinned);
		EResult result = SteamNetworkingMessages.SendMessageToUser(ref target, handle.AddrOfPinnedObject(), (uint)data.Length, ReliableFlag, WorldChannel);
		handle.Free();
		return result;
	}

	// one save at a time, shared by every guest waiting when it starts
	private IEnumerator SendWorlds()
	{
		_packing = true;
		while (_worldQueue.Count > 0)
		{
			List<ulong> guests = new List<ulong>(_worldQueue);
			_worldQueue.Clear();
			int load = worldLoads;
			SerializedWorld world = new SerializedWorld();
			if (_known == null) _known = Snapshot();
			StorageHelperController storage = GlobalControllers.storageHelperController;
			storage.SaveWorldToRamAsync(world);
			// both: the flag is shared with the game's own saves, and the devices are set a little before the rest
			float deadline = Time.unscaledTime + 60f;
			while ((world.devices == null || !storage.worldSerialized) && load == worldLoads && Time.unscaledTime < deadline) yield return null;
			byte[] all = world.devices == null || !storage.worldSerialized || load != worldLoads ? null : Pack(world);
			if (all == null) Debug.LogWarning("[MP] world not sent: the save failed or the world changed");
			foreach (ulong id in guests)
			{
				if (all == null) _sending.Remove(id);
				else StartCoroutine(SendWorld(id, all, load));
			}
		}
		_packing = false;
	}

	private static byte[] Pack(SerializedWorld world)
	{
		try
		{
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
			return packed.ToArray();
		}
		catch (Exception e)
		{
			Debug.LogException(e);
			return null;
		}
	}

	private byte[] NewIdBlock()
	{
		List<int> used = new List<int> { Controllers.worldController.NextDeviceId() };
		foreach (Device device in Controllers.worldController.devices) if (device != null) used.Add(device.guid);
		byte[] data = new byte[6];
		data[0] = Version;
		data[1] = MsgIds;
		BitConverter.GetBytes(_blocks.Next(used)).CopyTo(data, 2);
		return data;
	}

	private IEnumerator SendWorld(ulong id, byte[] all, int load)
	{
		Debug.Log("[MP] sending world: " + all.Length + " bytes");
		SendReliable(id, NewIdBlock());
		int offset = 0;
		float deadline = Time.unscaledTime + 30f;
		while (offset < all.Length && _members.Contains(id) && load == worldLoads && Time.unscaledTime < deadline)
		{
			int size = Math.Min(ChunkSize, all.Length - offset);
			byte[] data = new byte[Header + size];
			data[0] = Version;
			data[1] = MsgChunk;
			Buffer.BlockCopy(BitConverter.GetBytes(all.Length), 0, data, 2, 4);
			Buffer.BlockCopy(BitConverter.GetBytes(offset), 0, data, 6, 4);
			Buffer.BlockCopy(all, offset, data, Header, size);
			// waiting messages go first, the world takes what is left
			if (_outbox.IsEmpty(id) && TrySend(id, data) == EResult.k_EResultOK)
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
