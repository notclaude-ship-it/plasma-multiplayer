using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Community;

// voice settings, saved in BepInEx/config and shown in the game's Settings window
internal static class VoiceConfig
{
	private static readonly ConfigFile File = new ConfigFile(Path.Combine(Paths.ConfigPath, "PlasmaMultiplayer.voice.cfg"), true);
	public static readonly ConfigEntry<bool> Enabled = File.Bind("Voice", "Enabled", true, "Voice chat on or off");
	public static readonly ConfigEntry<bool> PushToTalk = File.Bind("Voice", "HoldToTalk", true, "False: the microphone stays open");
	public static readonly ConfigEntry<KeyCode> TalkKey = File.Bind("Voice", "PushToTalk", KeyCode.V, "Hold this key to talk");
	public static readonly ConfigEntry<float> Volume = File.Bind("Voice", "Volume", 100f, "Volume of the other players, 0 to 200");
}

internal static class VoiceSettings
{
	private const string SectionName = "VoiceSection";

	[HarmonyPostfix, HarmonyPatch(typeof(Visor.SettingsPopup), "OnReveal")]
	private static void Attach(Visor.SettingsPopup __instance)
	{
		Transform audio = __instance.masterVolumeSlider.transform.parent;
		if (audio.parent.Find(SectionName) != null) return;
		// right column, below the height of Misc: its FPS Feel box overflows into this column
		RectTransform section = new GameObject(SectionName, typeof(RectTransform)).GetComponent<RectTransform>();
		section.gameObject.layer = audio.gameObject.layer;
		section.SetParent(audio.parent, false);
		RectTransform from = (RectTransform)audio;
		section.anchorMin = from.anchorMin;
		section.anchorMax = from.anchorMax;
		section.pivot = from.pivot;
		section.sizeDelta = from.sizeDelta;
		section.anchoredPosition = new Vector2(from.anchoredPosition.x, -1360f);

		Transform title = audio.Find("Title");
		if (title != null)
		{
			GameObject copy = UnityEngine.Object.Instantiate(title.gameObject, section);
			foreach (TMP_Text text in copy.GetComponentsInChildren<TMP_Text>(true)) text.text = "VOICE CHAT";
		}

		Slider volume = UnityEngine.Object.Instantiate(__instance.masterVolumeSlider.gameObject, section).GetComponent<Slider>();
		volume.onValueChanged = new Slider.SliderEvent();
		volume.minValue = 0f;
		volume.maxValue = 200f;
		volume.SetValueWithoutNotify(VoiceConfig.Volume.Value);
		SetText(volume.transform, "Label", "Voice volume");
		TMP_Text value = SetText(volume.transform, "Value", Mathf.RoundToInt(volume.value).ToString());
		volume.onValueChanged.AddListener(v =>
		{
			VoiceConfig.Volume.Value = Mathf.Round(v);
			if (value != null) value.text = Mathf.RoundToInt(v).ToString();
		});

		Toggle(__instance, section, "Voice chat", -312f, VoiceConfig.Enabled);
		Toggle(__instance, section, "Hold to talk", -392f, VoiceConfig.PushToTalk);

		Button close = null;
		foreach (Button button in audio.parent.GetComponentsInChildren<Button>(true))
		{
			if (button.name == "Close Button") close = button;
		}
		MicrophoneNote(__instance, section);
		if (close == null) return;
		Button key = UnityEngine.Object.Instantiate(close, section);
		key.name = "TalkKeyButton";
		key.onClick = new Button.ButtonClickedEvent();
		RectTransform r = (RectTransform)key.transform;
		r.anchorMin = r.anchorMax = r.pivot = new Vector2(0f, 1f);
		r.anchoredPosition = new Vector2(0f, -475f);
		r.sizeDelta = new Vector2(480f, 75f);
		KeyCapture capture = key.gameObject.AddComponent<KeyCapture>();
		capture.label = key.GetComponentInChildren<TMP_Text>(true);
		capture.Show();
		key.onClick.AddListener(capture.Begin);
		MakeScrollable(__instance, (RectTransform)audio.parent, close.transform);
	}

	// Steam records the voice, so the microphone is chosen in Steam
	private static void MicrophoneNote(Visor.SettingsPopup popup, Transform section)
	{
		Transform source = popup.invertY.transform.Find("Label");
		if (source == null) return;
		TMP_Text note = UnityEngine.Object.Instantiate(source.gameObject, section).GetComponent<TMP_Text>();
		note.text = "Microphone: choose it in Steam\n(Friends list > Settings > Voice)";
		note.enableAutoSizing = true;
		note.fontSizeMin = 18f;
		note.fontSizeMax = 30f;
		note.alignment = TextAlignmentOptions.TopLeft;
		RectTransform r = note.rectTransform;
		r.anchorMin = r.anchorMax = r.pivot = new Vector2(0f, 1f);
		r.anchoredPosition = new Vector2(0f, -575f);
		r.sizeDelta = new Vector2(600f, 110f);
	}

	// moves every section into a scrolling area, the Close button stays in place
	private static void MakeScrollable(Visor.SettingsPopup popup, RectTransform root, Transform close)
	{
		List<Transform> sections = new List<Transform>();
		foreach (Transform child in root)
		{
			if (child != close) sections.Add(child);
		}

		ScrollRect scroll = UnityEngine.Object.Instantiate(popup.qualityScrollRect, root);
		scroll.name = "SettingsScroll";
		RectTransform area = (RectTransform)scroll.transform;
		area.anchorMin = Vector2.zero;
		area.anchorMax = Vector2.one;
		area.pivot = new Vector2(0.5f, 0.5f);
		// bottom: room for the Close button, right: room for the scrollbar
		area.offsetMin = new Vector2(-3f, 130f);
		area.offsetMax = new Vector2(43f, 3f);

		RectTransform content = scroll.content;
		foreach (Transform child in content) UnityEngine.Object.Destroy(child.gameObject);
		foreach (ContentSizeFitter fitter in content.GetComponents<ContentSizeFitter>()) UnityEngine.Object.DestroyImmediate(fitter);
		foreach (LayoutGroup layout in content.GetComponents<LayoutGroup>()) UnityEngine.Object.DestroyImmediate(layout);
		content.pivot = new Vector2(0f, 1f);
		content.anchorMin = new Vector2(0f, 1f);
		content.anchorMax = new Vector2(1f, 1f);
		content.sizeDelta = new Vector2(-40f, 2100f);
		content.anchoredPosition = Vector2.zero;
		foreach (Transform child in sections) child.SetParent(content, false);

		if (scroll.viewport.GetComponent<RectMask2D>() == null) scroll.viewport.gameObject.AddComponent<RectMask2D>();
		scroll.horizontal = false;
		scroll.vertical = true;
		scroll.scrollSensitivity = 60f;
		Canvas.ForceUpdateCanvases();
		scroll.verticalNormalizedPosition = 1f;
	}

	private static TMP_Text SetText(Transform parent, string child, string content)
	{
		TMP_Text text = parent.Find(child)?.GetComponent<TMP_Text>();
		if (text != null) text.text = content;
		return text;
	}

	private static void Toggle(Visor.SettingsPopup popup, Transform section, string label, float y, ConfigEntry<bool> entry)
	{
		Toggle toggle = UnityEngine.Object.Instantiate(popup.invertY.gameObject, section).GetComponent<Toggle>();
		toggle.onValueChanged = new Toggle.ToggleEvent();
		RectTransform r = (RectTransform)toggle.transform;
		r.anchoredPosition = new Vector2(0f, y);
		r.sizeDelta = new Vector2(480f, r.sizeDelta.y);
		SetText(toggle.transform, "Label", label);
		Transform symbol = toggle.transform.Find("Background/Border/Symbol");
		toggle.SetIsOnWithoutNotify(entry.Value);
		symbol?.gameObject.SetActive(entry.Value);
		toggle.onValueChanged.AddListener(on =>
		{
			entry.Value = on;
			symbol?.gameObject.SetActive(on);
		});
	}
}

// waits for the next key after a click
internal class KeyCapture : MonoBehaviour
{
	public TMP_Text label;
	private bool _waiting;

	public void Begin()
	{
		_waiting = true;
		if (label != null) label.text = "PRESS A KEY...";
	}

	public void Show()
	{
		_waiting = false;
		if (label != null) label.text = "TALK KEY: " + VoiceConfig.TalkKey.Value.ToString().ToUpperInvariant();
	}

	private void Update()
	{
		if (!_waiting || !Input.anyKeyDown) return;
		foreach (KeyCode code in Enum.GetValues(typeof(KeyCode)))
		{
			// left and right clicks are not usable
			if (code == KeyCode.Mouse0 || code == KeyCode.Mouse1 || !Input.GetKeyDown(code)) continue;
			if (code != KeyCode.Escape) VoiceConfig.TalkKey.Value = code;
			Show();
			return;
		}
	}

	private void OnDisable() => Show();
}
