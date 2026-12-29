using System;
using System.IO;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Visor;

public static class DebugPanel
{
	// taller DEBUG box: raise the height the opening animation goes to
	[HarmonyLib.HarmonyPostfix, HarmonyLib.HarmonyPatch(typeof(DialogBox), "Setup")]
	private static void MakeTaller(DialogBox __instance, string theTitle)
	{
		if (theTitle != "DEBUG") return;
		Transform mask = __instance.transform.GetChild(0);
		Transform background = mask.GetChild(0);
		foreach (var step in __instance.openSequence.sequenceds)
		{
			Component target = step.target as Component;
			if (target == null || target.transform != mask && target.transform != background) continue;
			if (step.toVector2Val.y > 0f) step.toVector2Val = new Vector2(step.toVector2Val.x, step.toVector2Val.y + 400f);
		}
	}

	public static void Attach(PauseMenu menu)
	{
		// one of the small buttons at the bottom, next to Settings
		Transform parent = menu.transform;
		if (parent.Find("DebugButton") != null) return;
		Transform settings = parent.Find("Settings Button");
		if (settings == null) return;

		Button copy = UnityEngine.Object.Instantiate(settings.GetComponent<Button>(), parent);
		copy.name = "DebugButton";
		copy.interactable = true;
		copy.onClick = new Button.ButtonClickedEvent();
		copy.onClick.AddListener(() => Open(menu));
		// no "Settings" hint on hover
		foreach (MonoBehaviour behaviour in copy.GetComponents<MonoBehaviour>())
		{
			foreach (var field in behaviour.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
			{
				if (field.FieldType.Name == "IDs") field.SetValue(behaviour, Enum.Parse(field.FieldType, "None"));
			}
		}
		Transform icon = copy.transform.Find("Icon");
		if (icon != null) icon.gameObject.SetActive(false);

		TMP_Text source = menu.homebaseButton.GetComponentInChildren<TMP_Text>(true);
		TMP_Text label = UnityEngine.Object.Instantiate(source, copy.transform);
		label.text = "DEBUG";
		label.alignment = TextAlignmentOptions.Center;
		label.enableAutoSizing = true;
		label.fontSizeMin = 18f;
		label.fontSizeMax = 36f;
		RectTransform area = label.rectTransform;
		area.anchorMin = Vector2.zero;
		area.anchorMax = Vector2.one;
		area.offsetMin = new Vector2(8f, 0f);
		area.offsetMax = new Vector2(-8f, 0f);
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
