using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using HarmonyLib;
using Rewired;
using Steamworks;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Community;

// Pause menu button, opening of the multiplayer window and text chat
public partial class Multiplayer
{
	private const int ChatChannel = 12;
	private const int MaxChatBytes = 600;

	private bool _window;
	private bool _typing;
	private bool _focusChat;
	private Visor.PauseMenu _menu;
	private readonly Options _form = new Options();
	private string _codeInput = "";
	private string _joinPassword = "";
	private string _chatInput = "";
	private readonly List<string> _chat = new List<string>();
	private float _chatUntil;
	private readonly List<ControllerMap> _blocked = new List<ControllerMap>();
	private CursorLockMode _lockBefore;
	private bool _cursorBefore;

	public static void AddMenuButton(Visor.PauseMenu menu)
	{
		Button source = menu.homebaseButton;
		Transform parent = source.transform.parent;
		if (parent.Find("ServersButton") != null) return;
		Button copy = Instantiate(source, parent);
		copy.name = "ServersButton";
		copy.interactable = true;
		copy.onClick = new Button.ButtonClickedEvent();
		copy.onClick.AddListener(() => Instance?.OpenWindow(menu));
		foreach (TMP_Text label in copy.GetComponentsInChildren<TMP_Text>(true)) label.text = "MULTIPLAYER";
	}

	// the eight side buttons share the height the game used for seven (the yellow line and the bottom row stay put)
	public static void LayoutMenu(Visor.PauseMenu menu)
	{
		Transform parent = menu.homebaseButton.transform.parent;
		string[] names = { "Resume Button", "Homebase Button", "ServersButton", "Devices Button", "Worlds Button", "Tutorial Button", "User Images Bottone", "Quit Button" };
		const float top = 390f, height = 960f, gap = 15f;
		float step = (height + gap) / names.Length;
		for (int i = 0; i < names.Length; i++)
		{
			RectTransform r = parent.Find(names[i]) as RectTransform;
			if (r == null) continue;
			r.sizeDelta = new Vector2(r.sizeDelta.x, step - gap);
			r.anchoredPosition = new Vector2(595f, top - i * step);
		}
		// bottom row: five buttons over the width of the side buttons
		string[] small = { "Settings Button", "Encyclopedia Button", "Discord Button", "Twitter Button", "DebugButton" };
		for (int i = 0; i < small.Length; i++)
		{
			RectTransform r = menu.transform.Find(small[i]) as RectTransform;
			if (r != null) r.anchoredPosition = new Vector2(230f + i * 170f, 300f);
		}
	}

	private void OpenWindow(Visor.PauseMenu menu)
	{
		Visor.Visor visor = Controllers.visorUIController.visor;
		if (_window || !visor.CanOpenGenericPopup()) return;
		CloseChat();
		_window = true;
		_menu = menu;
		if (menu != null) AccessTools.Method(typeof(Visor.PauseMenu), "Obscure").Invoke(menu, null);
		_lockBefore = Cursor.lockState;
		_cursorBefore = Cursor.visible;
		// only the keyboard: the window's buttons need the mouse
		BlockGameInput(true);
		RefreshList();
		visor.OpenGenericPopup(MultiplayerPopup.Template(), payload => WindowClosed(), null, false);
	}

	private void CloseWindow()
	{
		if (!_window || _popup == null || !_popup.canClose) return;
		_popup.canClose = false;
		_popup.Close();
	}

	private void WindowClosed()
	{
		_window = false;
		_popup = null;
		if (_menu != null && _menu.gameObject.activeInHierarchy) AccessTools.Method(typeof(Visor.PauseMenu), "Unobscure").Invoke(_menu, null);
		_menu = null;
		Cursor.lockState = _lockBefore;
		Cursor.visible = _cursorBefore;
	}

	private void CloseChat()
	{
		_typing = false;
		_chatInput = "";
	}

	// stop the game from reacting to the keys typed in our fields
	private void BlockGameInput(bool keyboardOnly = false)
	{
		if (_blocked.Count > 0 || !ReInput.isReady) return;
		foreach (ControllerMap map in ReInput.players.GetPlayer(0).controllers.maps.GetAllMaps())
		{
			if (!map.enabled || keyboardOnly && map.controllerType != ControllerType.Keyboard) continue;
			_blocked.Add(map);
		}
		foreach (ControllerMap map in _blocked) map.enabled = false;
	}

	private void UpdateUI()
	{
		// the game destroyed the window on its own (scene change)
		if (_window && _popup == null) WindowClosed();
		if (_window)
		{
			Cursor.lockState = CursorLockMode.None;
			Cursor.visible = true;
			if (Input.GetKeyDown(KeyCode.Escape)) CloseWindow();
			RefreshWindow();
		}
		// give the input back only once the closing key is released
		if (!_window && !_typing && _blocked.Count > 0 && !Input.GetKey(KeyCode.Escape) && !Input.GetKey(KeyCode.Return))
		{
			foreach (ControllerMap map in _blocked) map.enabled = true;
			_blocked.Clear();
		}
		if (_lobby.IsValid()) ReceiveChat();
		else if (_typing) CloseChat();
	}

	private void SendChat(string text)
	{
		text = text.Trim();
		if (text.Length == 0 || !_lobby.IsValid()) return;
		if (text.Length > 200) text = text.Substring(0, 200);
		byte[] body = Encoding.UTF8.GetBytes(text);
		byte[] data = new byte[body.Length + 1];
		data[0] = Version;
		body.CopyTo(data, 1);
		GCHandle handle = GCHandle.Alloc(data, GCHandleType.Pinned);
		foreach (ulong id in _members)
		{
			SteamNetworkingIdentity target = default(SteamNetworkingIdentity);
			target.SetSteamID64(id);
			SteamNetworkingMessages.SendMessageToUser(ref target, handle.AddrOfPinnedObject(), (uint)data.Length, ReliableFlag, ChatChannel);
		}
		handle.Free();
		AddChat(SteamFriends.GetPersonaName() + ": " + text);
	}

	private void ReceiveChat()
	{
		int count = SteamNetworkingMessages.ReceiveMessagesOnChannel(ChatChannel, _inbox, _inbox.Length);
		for (int i = 0; i < count; i++)
		{
			SteamNetworkingMessage_t message = Marshal.PtrToStructure<SteamNetworkingMessage_t>(_inbox[i]);
			ulong sender = message.m_identityPeer.GetSteamID64();
			if (message.m_cbSize > 1 && message.m_cbSize <= MaxChatBytes + 1 && _members.Contains(sender))
			{
				byte[] data = new byte[message.m_cbSize];
				Marshal.Copy(message.m_pData, data, 0, data.Length);
				if (data[0] == Version) AddChat(SteamFriends.GetFriendPersonaName(new CSteamID(sender)) + ": " + Encoding.UTF8.GetString(data, 1, data.Length - 1));
			}
			SteamNetworkingMessage_t.Release(_inbox[i]);
		}
	}

	private void AddChat(string line)
	{
		_chat.Add(line.Replace('\n', ' '));
		if (_chat.Count > 10) _chat.RemoveAt(0);
		_chatUntil = Time.unscaledTime + 10f;
	}

	private void DrawUI()
	{
		float scale = Mathf.Max(1f, Screen.height / 900f);
		Matrix4x4 before = GUI.matrix;
		GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f));
		// player names, lobby names and chat lines must not be read as rich text
		bool rich = GUI.skin.label.richText;
		GUI.skin.label.richText = false;
		float width = Screen.width / scale, height = Screen.height / scale;
		DrawChat(height);
		DrawVoice(height);
		GUI.skin.label.richText = rich;
		GUI.matrix = before;
	}

	private void DrawChat(float height)
	{
		if (!_lobby.IsValid()) return;
		Event e = Event.current;
		if (e.type == EventType.KeyDown)
		{
			bool enter = e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter;
			if (!_typing && enter && !_window && Cursor.lockState == CursorLockMode.Locked)
			{
				_typing = _focusChat = true;
				BlockGameInput();
				e.Use();
			}
			else if (_typing && (enter || e.keyCode == KeyCode.Escape))
			{
				if (enter) SendChat(_chatInput);
				CloseChat();
				e.Use();
			}
		}
		if (_typing || Time.unscaledTime < _chatUntil)
		{
			for (int i = 0; i < _chat.Count; i++) GUI.Label(new Rect(12f, height - 70f - (_chat.Count - i) * 20f, 600f, 22f), _chat[i]);
		}
		if (!_typing) return;
		GUI.SetNextControlName("mpchat");
		_chatInput = GUI.TextField(new Rect(10f, height - 62f, 500f, 24f), _chatInput, 200);
		if (_focusChat)
		{
			GUI.FocusControl("mpchat");
			if (e.type == EventType.Repaint) _focusChat = false;
		}
	}
}
