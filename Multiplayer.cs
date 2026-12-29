using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Steamworks;
using UnityEngine;

namespace Community;

// Etape 1 : salon Steam (amis) + positions des joueurs via le relais Steam
public partial class Multiplayer : MonoBehaviour
{
	private const int Channel = 10; // 0 a 3 sont utilises par le jeu
	private const int PacketSize = 22;
	private const byte Version = 10;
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
		_created = CallResult<LobbyCreated_t>.Create(OnCreated);
		_entered = CallResult<LobbyEnter_t>.Create(OnEntered);
		_joinRequested = Callback<GameLobbyJoinRequested_t>.Create(r => Join(r.m_steamIDLobby));
		_sessionRequest = Callback<SteamNetworkingMessagesSessionRequest_t>.Create(OnSessionRequest);
	}

	private void Start()
	{
		// invitation acceptee alors que le jeu etait ferme
		string[] args = Environment.GetCommandLineArgs();
		for (int i = 0; i < args.Length - 1; i++)
		{
			if (args[i] == "+connect_lobby" && ulong.TryParse(args[i + 1], out ulong id))
			{
				Join(new CSteamID(id));
			}
		}
	}

	private void Host()
	{
		if (_lobby.IsValid()) return;
		_status = "Creation du salon...";
		_created.Set(SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, 4));
	}

	private void Join(CSteamID lobby)
	{
		Leave();
		_status = "Connexion au salon...";
		_entered.Set(SteamMatchmaking.JoinLobby(lobby));
	}

	private void Leave()
	{
		if (_lobby.IsValid()) SteamMatchmaking.LeaveLobby(_lobby);
		_lobby = CSteamID.Nil;
		foreach (ulong id in new List<ulong>(_remotes.Keys)) Remove(id);
		_members.Clear();
		_status = "";
		ResetWorldSync();
	}

	private void OnCreated(LobbyCreated_t result, bool failed)
	{
		if (failed || result.m_eResult != EResult.k_EResultOK)
		{
			_status = "Echec de creation : " + result.m_eResult;
			return;
		}
		_lobby = new CSteamID(result.m_ulSteamIDLobby);
		SteamMatchmaking.SetLobbyData(_lobby, LobbyKey, Version.ToString());
		Debug.Log("[MP] salon cree " + _lobby.m_SteamID);
	}

	private void OnEntered(LobbyEnter_t result, bool failed)
	{
		CSteamID lobby = new CSteamID(result.m_ulSteamIDLobby);
		if (failed || result.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
		{
			_status = "Impossible de rejoindre le salon";
			return;
		}
		if (SteamMatchmaking.GetLobbyData(lobby, LobbyKey) != Version.ToString())
		{
			SteamMatchmaking.LeaveLobby(lobby);
			_status = "Version du mod incompatible";
			return;
		}
		_lobby = lobby;
		_wantWorld = SteamMatchmaking.GetLobbyOwner(lobby) != SteamUser.GetSteamID();
		_nextRequest = 0f;
		_loadingSince = Time.unscaledTime;
		Debug.Log("[MP] salon rejoint " + _lobby.m_SteamID);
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
			if (id != me) _members.Add(id);
		}
	}

	private static RigidbodyCharacter LocalCharacter()
	{
		WorldController world = Controllers.worldController;
		if (world == null || world.isLoadingWorld) return null;
		return world.character;
	}

	// option de lancement -mphost : heberger des qu'un monde est charge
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
		if (!_lobby.IsValid()) return;
		RefreshMembers();
		Receive();
		SyncWorld();
		SyncDevices();
		RigidbodyCharacter local = LocalCharacter();
		if (local != null && Time.unscaledTime >= _nextSend)
		{
			_nextSend = Time.unscaledTime + SendInterval;
			Send(local.position, local.container.rotation.eulerAngles.y, local.orientation.x);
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

	// copie du modele du joueur (Container/Character), meme decalage que le joueur local
	private static GameObject CreateBody(Vector3 position)
	{
		GameObject body = new GameObject("RemotePlayer");
		body.transform.position = position;
		Transform container = LocalCharacter().container;
		Transform source = container.Find("Character");
		if (source == null)
		{
			Debug.LogWarning("[MP] modele du joueur introuvable");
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
		Debug.Log("[MP] modele distant cree, decalage " + source.localPosition + " echelle " + source.localScale);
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
		Event e = Event.current;
		if (e.type == EventType.KeyDown)
		{
			if (e.keyCode == KeyCode.F9) Host();
			else if (e.keyCode == KeyCode.F10 && _lobby.IsValid()) SteamFriends.ActivateGameOverlayInviteDialog(_lobby);
			else if (e.keyCode == KeyCode.F11) Leave();
		}
		string text = _lobby.IsValid()
			? "MP : " + (_members.Count + 1) + " joueur(s) | F10 inviter | F11 quitter " + _worldStatus
			: "MP : F9 heberger " + _status;
		GUI.Label(new Rect(10, Screen.height - 25, 500, 20), text);
	}

	private void OnDestroy() => Leave();
}
