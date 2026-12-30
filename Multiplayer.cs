using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Steamworks;
using UnityEngine;

namespace Community;

// Step 1: Steam lobby (friends) + player positions through the Steam relay
public partial class Multiplayer : MonoBehaviour
{
	private const int Channel = 10; // 0 to 3 are used by the game
	private const int PacketSize = 22;
	private const byte Version = 18;
	private const string LobbyKey = "plasma_mp";
	private const float SendInterval = 0.05f;

	private class Remote
	{
		public GameObject body;
		public RectTransform label;
		public Vector3 target;
		public float yaw;
		public float pitch;
		public float lastSeen;
	}

	private readonly Dictionary<ulong, Remote> _remotes = new Dictionary<ulong, Remote>();
	private readonly HashSet<ulong> _members = new HashSet<ulong>();
	private readonly IntPtr[] _inbox = new IntPtr[32];
	private CSteamID _lobby;
	private float _nextSend;
	private string _status = "";
	private CallResult<LobbyCreated_t> _created;
	private CallResult<LobbyEnter_t> _entered;
	private Callback<GameLobbyJoinRequested_t> _joinRequested;
	private Callback<SteamNetworkingMessagesSessionRequest_t> _sessionRequest;

	private void Awake()
	{
		Application.runInBackground = true;
		InitLobbyBrowser();
		_created = CallResult<LobbyCreated_t>.Create(OnCreated);
		_entered = CallResult<LobbyEnter_t>.Create(OnEntered);
		_joinRequested = Callback<GameLobbyJoinRequested_t>.Create(r =>
		{
			_password = _joinPassword;
			Join(r.m_steamIDLobby);
		});
		_sessionRequest = Callback<SteamNetworkingMessagesSessionRequest_t>.Create(OnSessionRequest);
	}

	private void Start()
	{
		// invite accepted while the game was closed
		string[] args = Environment.GetCommandLineArgs();
		for (int i = 0; i < args.Length - 1; i++)
		{
			if (args[i] == "+connect_lobby" && ulong.TryParse(args[i + 1], out ulong id))
			{
				Join(new CSteamID(id));
			}
		}
	}

	// F9 and -mphost: friends only, 4 players, no password
	private void Host() => Create(new Options());

	private void Join(CSteamID lobby)
	{
		Leave();
		_status = "Joining lobby...";
		_entered.Set(SteamMatchmaking.JoinLobby(lobby));
	}

	private void Leave()
	{
		if (_lobby.IsValid()) SteamMatchmaking.LeaveLobby(_lobby);
		_lobby = CSteamID.Nil;
		foreach (ulong id in new List<ulong>(_remotes.Keys)) Remove(id);
		DropGuestMounts();
		_held.Clear();
		_members.Clear();
		_present.Clear();
		_presentKnown = false;
		_owner = 0;
		_status = "";
		_proof = "";
		_chat.Clear();
		CloseChat();
		ResetWorldSync();
		StopVoice();
	}

	private void OnCreated(LobbyCreated_t result, bool failed)
	{
		if (failed || result.m_eResult != EResult.k_EResultOK)
		{
			_status = "Creation failed: " + result.m_eResult;
			return;
		}
		_lobby = new CSteamID(result.m_ulSteamIDLobby);
		_status = "";
		SteamMatchmaking.SetLobbyData(_lobby, LobbyKey, Version.ToString());
		PublishOptions();
		Debug.Log("[MP] lobby created " + _lobby.m_SteamID);
	}

	private void OnEntered(LobbyEnter_t result, bool failed)
	{
		CSteamID lobby = new CSteamID(result.m_ulSteamIDLobby);
		if (failed || result.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
		{
			_status = "Could not join the lobby";
			return;
		}
		if (SteamMatchmaking.GetLobbyData(lobby, LobbyKey) != Version.ToString())
		{
			SteamMatchmaking.LeaveLobby(lobby);
			_status = "Incompatible mod version";
			return;
		}
		bool guest = SteamMatchmaking.GetLobbyOwner(lobby) != SteamUser.GetSteamID();
		bool locked = SteamMatchmaking.GetLobbyData(lobby, "salt").Length > 0;
		if (guest && locked && _password.Length == 0)
		{
			SteamMatchmaking.LeaveLobby(lobby);
			_status = "This lobby needs a password: type it, then join";
			OpenWindow(null);
			return;
		}
		_lobby = lobby;
		_status = "";
		if (guest) CloseWindow();
		if (guest && locked)
		{
			_proof = Proof(lobby, SteamUser.GetSteamID().m_SteamID);
			SteamMatchmaking.SetLobbyMemberData(lobby, "proof", _proof);
		}
		_wantWorld = SteamMatchmaking.GetLobbyOwner(lobby) != SteamUser.GetSteamID();
		_nextRequest = 0f;
		_loadingSince = Time.unscaledTime;
		Debug.Log("[MP] lobby joined " + _lobby.m_SteamID);
	}

	private void OnSessionRequest(SteamNetworkingMessagesSessionRequest_t request)
	{
		RefreshMembers();
		if (_members.Contains(request.m_identityRemote.GetSteamID64()))
		{
			SteamNetworkingMessages.AcceptSessionWithUser(ref request.m_identityRemote);
		}
	}

	private void RefreshMembers()
	{
		_members.Clear();
		if (!_lobby.IsValid()) return;
		ulong me = SteamUser.GetSteamID().m_SteamID;
		int count = SteamMatchmaking.GetNumLobbyMembers(_lobby);
		for (int i = 0; i < count; i++)
		{
			ulong id = SteamMatchmaking.GetLobbyMemberByIndex(_lobby, i).m_SteamID;
			if (id != me && Authorized(id)) _members.Add(id);
		}
		AnnouncePlayers();
	}

	private static RigidbodyCharacter LocalCharacter()
	{
		WorldController world = Controllers.worldController;
		if (world == null || world.isLoadingWorld) return null;
		return world.character;
	}

	// -mphost launch option: host as soon as a world is loaded
	private bool _autoHost = System.Array.IndexOf(System.Environment.GetCommandLineArgs(), "-mphost") >= 0;
	private float _worldSeen;

	private void AutoHost()
	{
		if (!_autoHost) return;
		if (_lobby.IsValid())
		{
			_autoHost = false;
		}
		else if (LocalCharacter() == null || Controllers.worldController.isLoadingWorld)
		{
			_worldSeen = 0f;
		}
		else if (_worldSeen == 0f)
		{
			_worldSeen = Time.unscaledTime;
		}
		else if (Time.unscaledTime - _worldSeen > 3f)
		{
			_autoHost = false;
			Host();
		}
	}

	private void Update()
	{
		AutoHost();
		UpdateUI();
		if (!_lobby.IsValid()) return;
		CheckRejected();
		if (!_lobby.IsValid()) return;
		RefreshMembers();
		WatchOwner();
		_outbox.Flush(_members);
		Receive();
		SyncWorld();
		SyncDevices();
		UpdateVoice();
		RigidbodyCharacter local = LocalCharacter();
		if (local != null && Time.unscaledTime >= _nextSend)
		{
			_nextSend = Time.unscaledTime + SendInterval;
			// a docked player moves with the station, its rigidbody does not
			Send(Controllers.worldController.isPlayerDocked ? local.container.position : local.position, local.container.rotation.eulerAngles.y, local.orientation.x);
		}
		foreach (ulong id in new List<ulong>(_remotes.Keys))
		{
			Remote remote = _remotes[id];
			if (local == null || remote.body == null || !_members.Contains(id) || Time.unscaledTime - remote.lastSeen > 3f)
			{
				Remove(id);
				continue;
			}
			float t = 1f - Mathf.Exp(-15f * Time.unscaledDeltaTime);
			Transform body = remote.body.transform;
			body.position = Vector3.Lerp(body.position, remote.target, t);
			body.rotation = Quaternion.Slerp(body.rotation, Quaternion.Euler(remote.pitch, remote.yaw, 0f), t);
		}
	}

	private void Send(Vector3 position, float yaw, float pitch)
	{
		byte[] data = new byte[PacketSize];
		data[0] = Version;
		Buffer.BlockCopy(new float[] { position.x, position.y, position.z, yaw, pitch }, 0, data, 2, 20);
		GCHandle handle = GCHandle.Alloc(data, GCHandleType.Pinned);
		foreach (ulong id in _members)
		{
			SteamNetworkingIdentity target = default(SteamNetworkingIdentity);
			target.SetSteamID64(id);
			SteamNetworkingMessages.SendMessageToUser(ref target, handle.AddrOfPinnedObject(), PacketSize, 0, Channel);
		}
		handle.Free();
	}

	private void Receive()
	{
		int count = SteamNetworkingMessages.ReceiveMessagesOnChannel(Channel, _inbox, _inbox.Length);
		for (int i = 0; i < count; i++)
		{
			SteamNetworkingMessage_t message = Marshal.PtrToStructure<SteamNetworkingMessage_t>(_inbox[i]);
			ulong sender = message.m_identityPeer.GetSteamID64();
			if (message.m_cbSize == PacketSize && _members.Contains(sender))
			{
				byte[] data = new byte[PacketSize];
				Marshal.Copy(message.m_pData, data, 0, PacketSize);
				if (data[0] == Version) Apply(sender, data);
			}
			SteamNetworkingMessage_t.Release(_inbox[i]);
		}
	}

	private void Apply(ulong id, byte[] data)
	{
		if (LocalCharacter() == null) return;
		float[] v = new float[5];
		Buffer.BlockCopy(data, 2, v, 0, 20);
		foreach (float f in v)
		{
			if (float.IsNaN(f) || float.IsInfinity(f)) return;
		}
		Vector3 position = new Vector3(v[0], v[1], v[2]);
		if (!_remotes.TryGetValue(id, out Remote remote) || remote.body == null)
		{
			if (remote != null && remote.label != null) Destroy(remote.label.gameObject);
			remote = new Remote { body = CreateBody(position) };
			_remotes[id] = remote;
		}
		remote.target = position;
		remote.yaw = v[3];
		remote.pitch = v[4];
		remote.lastSeen = Time.unscaledTime;
	}

	// copy of the player model (Container/Character), same offset as the local player
	private static GameObject CreateBody(Vector3 position)
	{
		GameObject body = new GameObject("RemotePlayer");
		body.transform.position = position;
		Transform container = LocalCharacter().container;
		Transform source = container.Find("Character");
		if (source == null)
		{
			Debug.LogWarning("[MP] player model not found");
			return body;
		}
		GameObject model = Instantiate(source.gameObject, body.transform);
		model.transform.localPosition = source.localPosition;
		model.transform.localRotation = source.localRotation;
		model.transform.localScale = source.localScale;
		model.SetActive(true);
		foreach (Collider collider in model.GetComponentsInChildren<Collider>(true)) Destroy(collider);
		foreach (Transform child in model.GetComponentsInChildren<Transform>(true)) child.gameObject.layer = 0;
		foreach (Renderer renderer in model.GetComponentsInChildren<Renderer>(true))
		{
			renderer.enabled = true;
			renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
		}
		Debug.Log("[MP] remote model created, offset " + source.localPosition + " scale " + source.localScale);
		return body;
	}

	private void Remove(ulong id)
	{
		if (_remotes.TryGetValue(id, out Remote remote))
		{
			if (remote.body != null) Destroy(remote.body);
			if (remote.label != null) Destroy(remote.label.gameObject);
		}
		_remotes.Remove(id);
	}

	private void OnGUI()
	{
		DrawUI();
		Event e = Event.current;
		if (e.type == EventType.KeyDown)
		{
			if (e.keyCode == KeyCode.F9) Host();
			else if (e.keyCode == KeyCode.F10 && _lobby.IsValid()) SteamFriends.ActivateGameOverlayInviteDialog(_lobby);
			else if (e.keyCode == KeyCode.F11) Leave();
		}
		string text = _lobby.IsValid()
			? "MP: " + (_members.Count + 1) + " player(s) | F10 invite | F11 leave | Enter chat " + (VoiceConfig.Enabled.Value && VoiceConfig.PushToTalk.Value ? "| hold " + VoiceConfig.TalkKey.Value + " to talk " : "") + _worldStatus
			: "MP: F9 host " + _status;
		GUI.Label(new Rect(10, Screen.height - 25, 500, 20), text);
	}

	private void OnDestroy() => Leave();
}
