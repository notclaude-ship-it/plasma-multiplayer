using System.Collections.Generic;
using System.Text;
using Steamworks;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Community;

// content of the game's own popup window, built from copies of the game's buttons, fields and labels
internal class MultiplayerPopup : Visor.ClientBase
{
	private static GameObject _template;

	public override string title => "MULTIPLAYER";
	public override Vector2 requiredSize => new Vector2(2200f, 1500f);
	// Escape and input blocking are handled by the plugin
	public override bool useDefaultInputSystem => false;

	public static GameObject Template()
	{
		if (_template != null) return _template;
		GameObject holder = new GameObject("MultiplayerTemplates");
		holder.SetActive(false);
		DontDestroyOnLoad(holder);
		_template = new GameObject("MultiplayerPopup", typeof(RectTransform), typeof(MultiplayerPopup));
		RectTransform r = (RectTransform)_template.transform;
		r.SetParent(holder.transform, false);
		r.anchorMin = Vector2.zero;
		r.anchorMax = Vector2.one;
		r.offsetMin = r.offsetMax = Vector2.zero;
		return _template;
	}

	public override void Setup(object setupData) => Multiplayer.Instance.BuildWindow(this);

	public override void OnReveal() => canClose = true;
}

public partial class Multiplayer
{
	private MultiplayerPopup _popup;
	private Visor.SettingsPopup _style;
	private TMP_InputField _fieldStyle;
	private Button _buttonStyle;
	private GameObject _browserPanel, _lobbyPanel;
	private RectTransform _serverRows, _memberRows;
	private TMP_Text _statusLabel, _lobbyName, _lobbyInfo;
	private Button _proximityButton;
	private string _shown;
	private float _nextRefresh;

	internal void BuildWindow(MultiplayerPopup popup)
	{
		_popup = popup;
		_shown = null;
		_nextRefresh = 0f;
		Visor.Visor visor = Controllers.visorUIController.visor;
		_style = visor.settingsPopupPrefab.GetComponentInChildren<Visor.SettingsPopup>(true);
		_fieldStyle = visor.createNewWorldPrefab.GetComponentInChildren<Visor.NewWorldPopup>(true).worldName;
		foreach (Button button in visor.settingsPopupPrefab.GetComponentsInChildren<Button>(true))
		{
			if (button.name == "Close Button") _buttonStyle = button;
		}
		RectTransform root = (RectTransform)popup.transform;

		_browserPanel = Panel(root);
		Transform b = _browserPanel.transform;
		// left column: join
		Text(b, "SERVERS", 0f, 0.5f, 0f, 70f);
		ButtonAt(b, "REFRESH", 0.3f, 0.5f, 0f, 80f, RefreshList);
		Text(b, "Password (locked servers)", 0f, 0.5f, -100f, 60f);
		Field(b, _joinPassword, 32, true, 0f, 0.5f, -165f, v => _joinPassword = v);
		_serverRows = ScrollAt(b, 0f, 0.5f, -265f, 480f);
		Text(b, "Join with a code", 0f, 0.5f, -780f, 60f);
		Field(b, _codeInput, 6, false, 0f, 0.32f, -845f, v => _codeInput = v);
		ButtonAt(b, "JOIN", 0.32f, 0.5f, -845f, 80f, () => JoinByCode(_codeInput, _joinPassword));
		// right column: create
		Text(b, "CREATE A LOBBY", 0.5f, 1f, 0f, 70f);
		Text(b, "Name", 0.5f, 1f, -100f, 60f);
		Field(b, _form.name, 40, false, 0.5f, 1f, -165f, v => _form.name = v);
		Text(b, "Password (optional)", 0.5f, 1f, -275f, 60f);
		Field(b, _form.password, 32, true, 0.5f, 1f, -340f, v => _form.password = v);
		PlayersSlider(b);
		TMP_Text visibility = null;
		Button cycle = ButtonAt(b, VisibilityText(), 0.5f, 1f, -680f, 90f, () =>
		{
			_form.visibility = (Visibility)(((int)_form.visibility + 1) % 3);
			visibility.text = VisibilityText();
		});
		visibility = cycle.GetComponentInChildren<TMP_Text>(true);
		TMP_Text proximity = null;
		Button toggle = ButtonAt(b, ProximityText(_form.proximity), 0.5f, 1f, -790f, 90f, () =>
		{
			_form.proximity = !_form.proximity;
			proximity.text = ProximityText(_form.proximity);
		});
		proximity = toggle.GetComponentInChildren<TMP_Text>(true);
		ButtonAt(b, "CREATE", 0.5f, 1f, -920f, 110f, () => Create(new Options { name = _form.name, password = _form.password, maxPlayers = _form.maxPlayers, visibility = _form.visibility, proximity = _form.proximity }));

		_lobbyPanel = Panel(root);
		Transform l = _lobbyPanel.transform;
		_lobbyName = Text(l, "", 0f, 1f, 0f, 80f);
		_lobbyInfo = Text(l, "", 0f, 1f, -100f, 70f);
		ButtonAt(l, "COPY CODE", 0f, 0.33f, -200f, 100f, () => GUIUtility.systemCopyBuffer = SteamMatchmaking.GetLobbyData(_lobby, "code"));
		ButtonAt(l, "INVITE FRIENDS", 0.33f, 0.66f, -200f, 100f, () => SteamFriends.ActivateGameOverlayInviteDialog(_lobby));
		ButtonAt(l, "LEAVE LOBBY", 0.66f, 1f, -200f, 100f, Leave);
		_proximityButton = ButtonAt(l, ProximityText(false), 0.2f, 0.8f, -320f, 90f, () =>
		{
			if (!IsHost()) return;
			SetProximity(!Proximity);
			_nextRefresh = 0f;
		});
		_memberRows = ScrollAt(l, 0f, 1f, -440f, 560f);

		// bottom row
		Button close = ButtonAt(root, "CLOSE", 0f, 0.22f, 0f, 110f, CloseWindow);
		RectTransform c = (RectTransform)close.transform;
		c.anchorMin = new Vector2(0f, 0f);
		c.anchorMax = new Vector2(0.22f, 0f);
		c.offsetMin = Vector2.zero;
		c.offsetMax = new Vector2(0f, 110f);
		_statusLabel = Text(root, "", 0.25f, 1f, 0f, 110f);
		RectTransform s = _statusLabel.rectTransform;
		s.anchorMin = new Vector2(0.25f, 0f);
		s.anchorMax = new Vector2(1f, 0f);
		s.offsetMin = Vector2.zero;
		s.offsetMax = new Vector2(0f, 110f);
		RefreshWindow();
	}

	private void RefreshWindow()
	{
		if (_popup == null) return;
		bool inLobby = _lobby.IsValid();
		_browserPanel.SetActive(!inLobby);
		_lobbyPanel.SetActive(inLobby);
		_statusLabel.text = _status + " " + _worldStatus;
		if (Time.unscaledTime < _nextRefresh) return;
		_nextRefresh = Time.unscaledTime + 0.25f;
		if (inLobby) RefreshLobby();
		else RefreshServers();
	}

	private void RefreshLobby()
	{
		_lobbyName.text = SteamMatchmaking.GetLobbyData(_lobby, "name");
		_lobbyInfo.text = "Code: " + SteamMatchmaking.GetLobbyData(_lobby, "code") + "    Players: " + SteamMatchmaking.GetNumLobbyMembers(_lobby) + "/" + SteamMatchmaking.GetLobbyMemberLimit(_lobby);
		_proximityButton.interactable = IsHost();
		foreach (TMP_Text text in _proximityButton.GetComponentsInChildren<TMP_Text>(true)) text.text = ProximityText(Proximity);
		List<string> names = new List<string> { SteamFriends.GetPersonaName() + " (you)" };
		foreach (ulong member in _members) names.Add(SteamFriends.GetFriendPersonaName(new CSteamID(member)));
		string key = "L" + string.Join("\n", names);
		if (key == _shown) return;
		_shown = key;
		Clear(_memberRows);
		for (int i = 0; i < names.Count; i++) Text(_memberRows, names[i], 0f, 1f, -i * 75f, 70f);
		_memberRows.sizeDelta = new Vector2(0f, names.Count * 75f);
	}

	private void RefreshServers()
	{
		List<CSteamID> lobbies = new List<CSteamID>();
		StringBuilder key = new StringBuilder("S");
		foreach (CSteamID lobby in _found)
		{
			if (SteamMatchmaking.GetLobbyData(lobby, LobbyKey) != Version.ToString()) continue;
			lobbies.Add(lobby);
			key.Append(lobby.m_SteamID).Append(ServerText(lobby));
		}
		if (key.ToString() == _shown) return;
		_shown = key.ToString();
		Clear(_serverRows);
		if (lobbies.Count == 0) Text(_serverRows, "No server found", 0f, 1f, 0f, 70f);
		for (int i = 0; i < lobbies.Count; i++)
		{
			CSteamID lobby = lobbies[i];
			Text(_serverRows, ServerText(lobby), 0f, 0.72f, -i * 100f, 90f);
			ButtonAt(_serverRows, "JOIN", 0.72f, 1f, -i * 100f, 90f, () =>
			{
				_password = _joinPassword;
				Join(lobby);
			});
		}
		_serverRows.sizeDelta = new Vector2(0f, lobbies.Count * 100f);
	}

	private static string ServerText(CSteamID lobby)
	{
		string locked = SteamMatchmaking.GetLobbyData(lobby, "salt").Length > 0 ? "[locked] " : "";
		return locked + SteamMatchmaking.GetLobbyData(lobby, "name") + "  " + SteamMatchmaking.GetNumLobbyMembers(lobby) + "/" + SteamMatchmaking.GetLobbyMemberLimit(lobby);
	}

	private string VisibilityText() => _form.visibility == Visibility.Public ? "VISIBILITY: PUBLIC"
		: _form.visibility == Visibility.Hidden ? "VISIBILITY: HIDDEN" : "VISIBILITY: FRIENDS";

	private static string ProximityText(bool on) => on ? "PROXIMITY VOICE: ON" : "PROXIMITY VOICE: OFF";

	private static GameObject Panel(RectTransform root)
	{
		RectTransform r = new GameObject("Panel", typeof(RectTransform)).GetComponent<RectTransform>();
		r.gameObject.layer = root.gameObject.layer;
		r.SetParent(root, false);
		r.anchorMin = Vector2.zero;
		r.anchorMax = Vector2.one;
		r.offsetMin = r.offsetMax = Vector2.zero;
		return r.gameObject;
	}

	// from the top of the parent, between two fractions of its width
	private static void Place(RectTransform r, float left, float right, float y, float height)
	{
		r.anchorMin = new Vector2(left, 1f);
		r.anchorMax = new Vector2(right, 1f);
		r.pivot = new Vector2(0.5f, 1f);
		r.offsetMin = new Vector2(20f, y - height);
		r.offsetMax = new Vector2(-20f, y);
	}

	private TMP_Text Text(Transform parent, string content, float left, float right, float y, float height)
	{
		TMP_Text text = Instantiate(_style.invertY.transform.Find("Label").gameObject, parent).GetComponent<TMP_Text>();
		// player and lobby names must not be read as rich text
		text.richText = false;
		text.text = content;
		text.fontSizeMax = text.fontSize;
		text.fontSizeMin = 18f;
		text.enableAutoSizing = true;
		Place(text.rectTransform, left, right, y, height);
		return text;
	}

	private Button ButtonAt(Transform parent, string content, float left, float right, float y, float height, System.Action action)
	{
		Button button = Instantiate(_buttonStyle, parent);
		button.name = content;
		button.interactable = true;
		button.onClick = new Button.ButtonClickedEvent();
		button.onClick.AddListener(() => action());
		foreach (TMP_Text text in button.GetComponentsInChildren<TMP_Text>(true)) text.text = content;
		Place((RectTransform)button.transform, left, right, y, height);
		return button;
	}

	private void Field(Transform parent, string value, int limit, bool password, float left, float right, float y, System.Action<string> changed)
	{
		TMP_InputField field = Instantiate(_fieldStyle.gameObject, parent).GetComponent<TMP_InputField>();
		field.onValueChanged = new TMP_InputField.OnChangeEvent();
		field.onSubmit = new TMP_InputField.SubmitEvent();
		field.onEndEdit = new TMP_InputField.SubmitEvent();
		field.contentType = password ? TMP_InputField.ContentType.Password : TMP_InputField.ContentType.Standard;
		field.characterLimit = limit;
		field.SetTextWithoutNotify(value);
		field.onValueChanged.AddListener(v => changed(v));
		Place((RectTransform)field.transform, left, right, y, 80f);
	}

	private void PlayersSlider(Transform parent)
	{
		Text(parent, "Max players", 0.5f, 1f, -450f, 60f);
		Slider slider = Instantiate(_style.masterVolumeSlider.gameObject, parent).GetComponent<Slider>();
		slider.onValueChanged = new Slider.SliderEvent();
		slider.wholeNumbers = true;
		slider.minValue = 2f;
		slider.maxValue = 8f;
		slider.SetValueWithoutNotify(_form.maxPlayers);
		Transform label = slider.transform.Find("Label");
		if (label != null) label.gameObject.SetActive(false);
		TMP_Text value = slider.transform.Find("Value")?.GetComponent<TMP_Text>();
		if (value != null) value.text = _form.maxPlayers.ToString();
		slider.onValueChanged.AddListener(v =>
		{
			_form.maxPlayers = Mathf.RoundToInt(v);
			if (value != null) value.text = _form.maxPlayers.ToString();
		});
		RectTransform r = (RectTransform)slider.transform;
		Place(r, 0.5f, 1f, -560f, 50f);
		// room for the value on the right
		r.offsetMax = new Vector2(-150f, r.offsetMax.y);
	}

	private RectTransform ScrollAt(Transform parent, float left, float right, float y, float height)
	{
		ScrollRect scroll = Instantiate(_style.qualityScrollRect, parent);
		Place((RectTransform)scroll.transform, left, right, y, height);
		RectTransform content = scroll.content;
		Clear(content);
		foreach (ContentSizeFitter fitter in content.GetComponents<ContentSizeFitter>()) DestroyImmediate(fitter);
		foreach (LayoutGroup layout in content.GetComponents<LayoutGroup>()) DestroyImmediate(layout);
		content.pivot = new Vector2(0f, 1f);
		content.anchorMin = new Vector2(0f, 1f);
		content.anchorMax = new Vector2(1f, 1f);
		content.sizeDelta = Vector2.zero;
		content.anchoredPosition = Vector2.zero;
		if (scroll.viewport.GetComponent<RectMask2D>() == null) scroll.viewport.gameObject.AddComponent<RectMask2D>();
		scroll.horizontal = false;
		scroll.vertical = true;
		scroll.scrollSensitivity = 60f;
		return content;
	}

	private static void Clear(Transform parent)
	{
		foreach (Transform child in parent) Destroy(child.gameObject);
	}
}
