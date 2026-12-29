using System.Collections.Generic;
using System.Runtime.InteropServices;
using TMPro;
using UnityEngine;

namespace Community;

// Liste des joueurs, affichee tant que la touche ² est maintenue
public partial class Multiplayer
{
	[DllImport("user32.dll")]
	private static extern uint MapVirtualKey(uint code, uint mapType);

	[DllImport("user32.dll")]
	private static extern short GetAsyncKeyState(int key);

	private GameObject _list;
	private int _listCount;
	private readonly Dictionary<ulong, RectTransform> _listItems = new Dictionary<ulong, RectTransform>();

	// touche physique sous Echap (code 0x29), quelle que soit la disposition du clavier
	private static bool ListKeyHeld()
	{
		return Application.isFocused && (GetAsyncKeyState((int)MapVirtualKey(0x29, 1)) & 0x8000) != 0;
	}

	private void UpdateList()
	{
		bool show = _lobby.IsValid() && LocalCharacter() != null && ListKeyHeld();
		if (_list != null && (!show || _listCount != _members.Count + 1))
		{
			Destroy(_list);
			_list = null;
			_listItems.Clear();
		}
		if (!show) return;
		if (_list == null) CreateList();
		foreach (KeyValuePair<ulong, RectTransform> pair in _listItems) ShowAvatar(pair.Key, pair.Value);
	}

	private void CreateList()
	{
		if (!FindUI(out Canvas root, out Visor.ProcessorUI ui)) return;
		_list = new GameObject("PlayerList", typeof(RectTransform));
		_list.layer = root.gameObject.layer;
		RectTransform panel = (RectTransform)_list.transform;
		panel.SetParent(root.transform, false);
		panel.anchorMin = panel.anchorMax = new Vector2(0.5f, 0.75f);
		panel.sizeDelta = Vector2.zero;

		List<ulong> ids = new List<ulong> { Steamworks.SteamUser.GetSteamID().m_SteamID };
		ids.AddRange(_members);
		_listCount = ids.Count;
		float y = 0f;
		foreach (ulong id in ids)
		{
			RectTransform item = CreateItem(id, panel, root, ui, out Vector2 size);
			if (y == 0f && ui.separatorPrefab != null)
			{
				GameObject title = Instantiate(ui.separatorPrefab, panel, false);
				foreach (Transform child in title.GetComponentsInChildren<Transform>(true)) child.gameObject.layer = root.gameObject.layer;
				title.GetComponentInChildren<TextMeshProUGUI>(true).text = "PLAYERS";
				RectTransform header = (RectTransform)title.transform;
				float height = header.rect.height;
				header.anchorMin = header.anchorMax = new Vector2(0.5f, 0.5f);
				header.pivot = new Vector2(0.5f, 0f);
				header.sizeDelta = new Vector2(size.x, height);
				header.anchoredPosition = new Vector2(0f, 4f);
			}
			item.pivot = new Vector2(0.5f, 1f);
			item.anchoredPosition = new Vector2(0f, y);
			y -= size.y + 4f;
			_listItems[id] = item;
		}
	}
}
