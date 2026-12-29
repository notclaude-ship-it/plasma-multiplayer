using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using Steamworks;
using UnityEngine;

namespace Community;

// Lobby options (visibility, player limit, password, join code) and server browser data
public partial class Multiplayer
{
	public static Multiplayer Instance;

	private enum Visibility { Public, Hidden, FriendsOnly }

	private class Options
	{
		public string name = "";
		public string password = "";
		public int maxPlayers = 4;
		public Visibility visibility = Visibility.FriendsOnly;
		public bool proximity;
	}

	private Options _pending = new Options();
	private string _password = "";
	private string _proof = "";
	private readonly Dictionary<string, string> _proofs = new Dictionary<string, string>();
	private readonly List<CSteamID> _found = new List<CSteamID>();
	private CallResult<LobbyMatchList_t> _listed;
	private CallResult<LobbyMatchList_t> _codeSearch;

	private void InitLobbyBrowser()
	{
		Instance = this;
		_listed = CallResult<LobbyMatchList_t>.Create(OnListed);
		_codeSearch = CallResult<LobbyMatchList_t>.Create(OnCodeFound);
	}

	private void Create(Options options)
	{
		if (_lobby.IsValid()) return;
		_pending = options;
		_password = options.password;
		_status = "Creating lobby...";
		// a hidden lobby is public for Steam (so that the code finds it) but flagged out of the list
		ELobbyType type = options.visibility == Visibility.FriendsOnly ? ELobbyType.k_ELobbyTypeFriendsOnly : ELobbyType.k_ELobbyTypePublic;
		_created.Set(SteamMatchmaking.CreateLobby(type, Mathf.Clamp(options.maxPlayers, 2, 8)));
	}

	private void PublishOptions()
	{
		string name = _pending.name.Trim();
		if (name.Length == 0) name = SteamFriends.GetPersonaName() + "'s world";
		SteamMatchmaking.SetLobbyData(_lobby, "name", name);
		SteamMatchmaking.SetLobbyData(_lobby, "hidden", _pending.visibility == Visibility.Hidden ? "1" : "0");
		SetProximity(_pending.proximity);
		const string letters = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
		char[] code = new char[6];
		byte[] random = Guid.NewGuid().ToByteArray();
		for (int i = 0; i < code.Length; i++) code[i] = letters[random[i] % letters.Length];
		SteamMatchmaking.SetLobbyData(_lobby, "code", new string(code));
		if (_password.Length > 0)
		{
			SteamMatchmaking.SetLobbyData(_lobby, "salt", Convert.ToBase64String(Guid.NewGuid().ToByteArray()));
			// guests check the host like any other member: without this they ignore it
			SteamMatchmaking.SetLobbyMemberData(_lobby, "proof", Proof(_lobby, SteamUser.GetSteamID().m_SteamID));
		}
	}

	// lobby data: only the owner can write it, every member receives the changes
	private bool Proximity => SteamMatchmaking.GetLobbyData(_lobby, "prox") == "1";
	private void SetProximity(bool on) => SteamMatchmaking.SetLobbyData(_lobby, "prox", on ? "1" : "0");

	// each member proves it knows the password; the proof is tied to its Steam ID so it cannot be copied
	private string Proof(CSteamID lobby, ulong id)
	{
		string salt = SteamMatchmaking.GetLobbyData(lobby, "salt");
		if (salt.Length == 0) return "";
		string key = salt + id + ":" + _password;
		if (!_proofs.TryGetValue(key, out string proof))
		{
			using (Rfc2898DeriveBytes derive = new Rfc2898DeriveBytes(_password + ":" + id, Convert.FromBase64String(salt), 20000))
			{
				proof = Convert.ToBase64String(derive.GetBytes(20));
			}
			_proofs[key] = proof;
		}
		return proof;
	}

	// members with a wrong password are ignored: nothing is sent to them or accepted from them
	private bool Authorized(ulong id)
	{
		if (SteamMatchmaking.GetLobbyData(_lobby, "salt").Length == 0) return true;
		string sent = SteamMatchmaking.GetLobbyMemberData(_lobby, new CSteamID(id), "proof");
		if (sent.Length == 0) return false;
		if (sent == Proof(_lobby, id)) return true;
		if (SteamMatchmaking.GetLobbyOwner(_lobby) == SteamUser.GetSteamID() && SteamMatchmaking.GetLobbyData(_lobby, "no_" + id) != sent)
		{
			SteamMatchmaking.SetLobbyData(_lobby, "no_" + id, sent);
		}
		return false;
	}

	private void CheckRejected()
	{
		if (_proof.Length == 0 || SteamMatchmaking.GetLobbyOwner(_lobby) == SteamUser.GetSteamID()) return;
		if (SteamMatchmaking.GetLobbyData(_lobby, "no_" + SteamUser.GetSteamID().m_SteamID) != _proof) return;
		Leave();
		_status = "Wrong password";
	}

	private void RefreshList()
	{
		_found.Clear();
		SteamMatchmaking.AddRequestLobbyListStringFilter(LobbyKey, Version.ToString(), ELobbyComparison.k_ELobbyComparisonEqual);
		SteamMatchmaking.AddRequestLobbyListDistanceFilter(ELobbyDistanceFilter.k_ELobbyDistanceFilterWorldwide);
		_listed.Set(SteamMatchmaking.RequestLobbyList());
		// friends-only lobbies are not returned by the search: ask through the friend list
		int count = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
		for (int i = 0; i < count; i++)
		{
			CSteamID friend = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
			if (!SteamFriends.GetFriendGamePlayed(friend, out FriendGameInfo_t game) || game.m_gameID.AppID() != SteamUtils.GetAppID() || !game.m_steamIDLobby.IsValid()) continue;
			SteamMatchmaking.RequestLobbyData(game.m_steamIDLobby);
			if (!_found.Contains(game.m_steamIDLobby)) _found.Add(game.m_steamIDLobby);
		}
	}

	private void OnListed(LobbyMatchList_t result, bool failed)
	{
		if (failed) return;
		for (int i = 0; i < result.m_nLobbiesMatching; i++)
		{
			CSteamID lobby = SteamMatchmaking.GetLobbyByIndex(i);
			if (SteamMatchmaking.GetLobbyData(lobby, "hidden") != "1" && !_found.Contains(lobby)) _found.Add(lobby);
		}
	}

	private void JoinByCode(string code, string password)
	{
		_password = password;
		_status = "Looking for the lobby...";
		SteamMatchmaking.AddRequestLobbyListStringFilter(LobbyKey, Version.ToString(), ELobbyComparison.k_ELobbyComparisonEqual);
		SteamMatchmaking.AddRequestLobbyListStringFilter("code", code.Trim().ToUpperInvariant(), ELobbyComparison.k_ELobbyComparisonEqual);
		SteamMatchmaking.AddRequestLobbyListDistanceFilter(ELobbyDistanceFilter.k_ELobbyDistanceFilterWorldwide);
		_codeSearch.Set(SteamMatchmaking.RequestLobbyList());
	}

	private void OnCodeFound(LobbyMatchList_t result, bool failed)
	{
		if (failed || result.m_nLobbiesMatching == 0) _status = "No lobby with this code";
		else Join(SteamMatchmaking.GetLobbyByIndex(0));
	}
}
