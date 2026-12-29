using System;
using System.IO;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Visor;

public static class DebugPanel
{
	public static void Attach(PauseMenu menu)
	{
		Button source = menu.homebaseButton;
		Transform parent = source.transform.parent;
		if (parent.Find("DebugButton") != null) return;

		Button copy = UnityEngine.Object.Instantiate(source, parent);
		copy.name = "DebugButton";
		copy.interactable = true;
		copy.onClick = new Button.ButtonClickedEvent();
		copy.onClick.AddListener(() => Open(menu));

		foreach (TMP_Text label in copy.GetComponentsInChildren<TMP_Text>(true))
			label.text = "DEBUG";

		Canvas.ForceUpdateCanvases();
		RectTransform origin = (RectTransform)source.transform;
		float step = origin.rect.height + 10f;
		foreach (Button other in menu.GetComponentsInChildren<Button>(true))
		{
			RectTransform r = (RectTransform)other.transform;
			Debug.Log("[DebugPanel] " + other.name + " parent=" + r.parent.name + " pos=" + r.anchoredPosition + " size=" + r.rect.size);
			if (other != copy && r.parent == parent && r.localPosition.y < origin.localPosition.y - 1f)
			{
				r.anchoredPosition += new Vector2(0f, -step);
			}
		}
		((RectTransform)copy.transform).anchoredPosition = origin.anchoredPosition + new Vector2(0f, -step);
	}

	private static void Open(PauseMenu menu)
	{
		string dll = typeof(PauseMenu).Assembly.Location;
		string info =
			"Built: " + BuildInfo.Date + "\n" +
			"Built from: " + BuildInfo.SourceDir + "\n" +
			"Machine: " + BuildInfo.Machine + "\n" +
			".NET SDK: " + BuildInfo.Sdk + "\n" +
			"Loaded DLL: " + dll + "\n" +
			"DLL modified: " + File.GetLastWriteTime(dll) + "\n" +
			"Game data: " + Application.dataPath + "\n" +
			"Game version: " + menu.version.text + "\n" +
			"Unity: " + Application.unityVersion + "\n" +
			"CLR: " + Environment.Version;

		HarmonyLib.AccessTools.Method(typeof(PauseMenu), "Obscure").Invoke(menu, null);
		Controllers.visorUIController.visor.OpenDialogBox("DEBUG", info, null, "CLOSE", "COPY", delegate(Visor.DialogBoxResponses response)
		{
			if (response == Visor.DialogBoxResponses.Custom)
				GUIUtility.systemCopyBuffer = info;
			else
				HarmonyLib.AccessTools.Method(typeof(PauseMenu), "Unobscure").Invoke(menu, null);
		}, dontCloseOnCustom: true);
		AddScroll();
	}

	// Replace the fixed message with the scrolling list from the Settings menu
	private static void AddScroll()
	{
		Visor visor = Controllers.visorUIController.visor;
		DialogBox box = visor.dialogBoxCanvas.GetComponentInChildren<DialogBox>();
		SettingsPopup settings = visor.settingsPopupPrefab.GetComponentInChildren<SettingsPopup>(true);
		TextMeshProUGUI message = box.message;

		ScrollRect scroll = UnityEngine.Object.Instantiate(settings.qualityScrollRect, message.transform.parent);
		scroll.name = "DebugScroll";
		RectTransform area = (RectTransform)scroll.transform;
		RectTransform from = message.rectTransform;
		area.anchorMin = from.anchorMin;
		area.anchorMax = from.anchorMax;
		area.pivot = from.pivot;
		area.anchoredPosition = from.anchoredPosition;
		area.sizeDelta = from.sizeDelta;

		foreach (Transform child in scroll.content)
			UnityEngine.Object.Destroy(child.gameObject);

		VerticalLayoutGroup layout = scroll.content.GetComponent<VerticalLayoutGroup>();
		layout.childControlWidth = true;
		layout.childControlHeight = true;
		layout.childForceExpandWidth = true;
		layout.childForceExpandHeight = false;
		layout.padding = new RectOffset(10, 50, 10, 10);

		TextMeshProUGUI text = UnityEngine.Object.Instantiate(message, scroll.content);
		text.alignment = TextAlignmentOptions.TopLeft;
		text.enableAutoSizing = false;
		text.enableWordWrapping = true;
		text.overflowMode = TextOverflowModes.Overflow;
		text.raycastTarget = true;

		if (scroll.viewport.GetComponent<RectMask2D>() == null)
			scroll.viewport.gameObject.AddComponent<RectMask2D>();

		message.gameObject.SetActive(false);
		scroll.horizontal = false;
		scroll.vertical = true;
		scroll.scrollSensitivity = 40f;
		Canvas.ForceUpdateCanvases();
		scroll.verticalNormalizedPosition = 1f;
	}
}
