using System.Collections.Generic;
using Steamworks;
using UnityEngine;

namespace Community;

// Arrivals, departures and host changes
public partial class Multiplayer
{
	private readonly HashSet<ulong> _present = new HashSet<ulong>();
	private bool _presentKnown;
	private ulong _owner;

	private void AnnouncePlayers()
	{
		// those already there when we arrive are not news
		if (!_presentKnown)
		{
			_presentKnown = true;
			_present.UnionWith(_members);
			return;
		}
		foreach (ulong id in _members)
		{
			if (_present.Add(id)) AddChat(SteamFriends.GetFriendPersonaName(new CSteamID(id)) + " joined");
		}
		if (_present.Count == _members.Count) return;
		foreach (ulong id in new List<ulong>(_present))
		{
			if (_members.Contains(id)) continue;
			_present.Remove(id);
			AddChat(SteamFriends.GetFriendPersonaName(new CSteamID(id)) + " left");
		}
	}

	// when the host leaves, Steam gives the lobby to another player
	private void WatchOwner()
	{
		ulong owner = SteamMatchmaking.GetLobbyOwner(_lobby).m_SteamID;
		if (owner == 0 || owner == _owner) return;
		bool first = _owner == 0;
		_owner = owner;
		if (first) return;
		ResetTracks();
		_incoming = null;
		_received = 0;
		_nextRequest = 0f;
		_loadingSince = Time.unscaledTime;
		if (!IsHost())
		{
			AddChat(SteamFriends.GetFriendPersonaName(new CSteamID(owner)) + " is now the host");
			return;
		}
		AddChat("You are now the host");
		Debug.Log("[MP] we are now the host");
		_worldStatus = "";
		// what we wear or use is ours alone now, no longer reported to a host
		_wearing = _dockedAt = _using = _focused = null;
		_wornGuid = -1;
		_seenLoad = worldLoads;
		// the blocks given by the previous host are unknown: start well above ours
		_blocks.SkipTo(_idBlock + 64);
		bool sharedWorld = !_wantWorld && LocalCharacter() != null && _expectedWorld != null && Controllers.worldController.worldMetaData.filename == _expectedWorld;
		_wantWorld = false;
		if (sharedWorld)
		{
			// same world as the other guests: carry on from here
			_inWorld.UnionWith(_members);
			if (_known == null) _known = Snapshot();
		}
		else
		{
			// the world never reached us: the others move to ours
			ResetDeviceSync();
			_announce = true;
			_announceAt = 0f;
		}
	}
}
