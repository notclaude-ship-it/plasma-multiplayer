using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Community;

// World change on the host, and loading screen for the guest
public partial class Multiplayer
{
	public static int worldLoads; // incremented by WorldController.RunLoadWorld

	private const byte MsgNewWorld = 7;

	private int _seenLoad;
	private bool _announce;
	private float _announceAt;

	// true until the host has finished loading and announced its new world
	private bool WorldChanging => _announce || _seenLoad != worldLoads;

	private void WatchWorld()
	{
		if (_seenLoad != worldLoads)
		{
			_seenLoad = worldLoads;
			if (!IsHost()) return;
			ResetDeviceSync();
			_announce = true;
			_announceAt = 0f;
		}
		if (!_announce) return;
		// world loaded and devices built, then 2 s of quiet
		bool ready = LocalCharacter() != null;
		if (ready)
		{
			foreach (Device device in Controllers.worldController.devices) ready &= device == null || !device.isLoading;
		}
		if (!ready) _announceAt = 0f;
		else if (_announceAt == 0f) _announceAt = Time.unscaledTime + 2f;
		else if (Time.unscaledTime >= _announceAt)
		{
			_announce = false;
			Broadcast(new byte[] { Version, MsgNewWorld });
			Debug.Log("[MP] new world announced");
		}
	}

	private void OnNewWorld()
	{
		ResetDeviceSync();
		_grabbed = -1;
		_incoming = null;
		_received = 0;
		_wantWorld = true;
		_nextRequest = 0f;
		_loadingSince = Time.unscaledTime;
		Debug.Log("[MP] the host changed world");
	}

	private GameObject _loading;
	private LoadingScreen _loadingScreen; // the game's prefab
	private RectTransform _loadingFill;
	private TextMeshProUGUI _loadingText;
	private float _loadingSince; // last progress
	private float _closingSince;

	private void UpdateLoading()
	{
		bool loaded = _expectedWorld != null && LocalCharacter() != null && Controllers.worldController.worldMetaData.filename == _expectedWorld;
		if (loaded && !_wantWorld) _worldStatus = "";
		bool busy = _lobby.IsValid() && !IsHost() && (_wantWorld || (_expectedWorld != null && !loaded));
		// no news for 60 s: give control back to the player
		if (!busy || Time.unscaledTime - _loadingSince > 60f)
		{
			if (_loading == null) return;
			// the game's closing animation (green LED, then fade)
			if (_closingSince == 0f)
			{
				_closingSince = Time.unscaledTime;
				_loadingScreen.End();
			}
			if (_loadingScreen.isDone || Time.unscaledTime - _closingSince > 10f) DestroyLoading();
			return;
		}
		// the game only loads a world while playing: leave the pause menu once the download is done
		if (!_wantWorld) ResumeFromPauseMenu();
		if (_closingSince != 0f) DestroyLoading();
		if (_loading == null && !CreateLoading()) return;
		float progress = !_wantWorld ? 1f : _incoming == null ? 0f : (float)_received / _incoming.Length;
		_loadingFill.anchorMax = new Vector2(progress, 1f);
		string step = !_wantWorld ? "LOADING WORLD" : _incoming == null ? "WAITING FOR HOST" : "DOWNLOADING WORLD";
		_loadingText.text = step + "  " + Mathf.FloorToInt(progress * 100f) + "%";
	}

	private float _nextResume;

	private void ResumeFromPauseMenu()
	{
		if (Time.unscaledTime < _nextResume || Controllers.visorUIController == null) return;
		Visor.Visor visor = Controllers.visorUIController.visor;
		Visor.PauseMenu menu = visor == null ? null : HarmonyLib.Traverse.Create(visor).Field("pauseMenu").GetValue<Visor.PauseMenu>();
		if (menu == null || !menu.gameObject.activeInHierarchy) return;
		_nextResume = Time.unscaledTime + 0.5f;
		CloseWindow();
		menu.Resume();
	}

	private void DestroyLoading()
	{
		if (_loading != null) Destroy(_loading);
		_loading = null;
		_closingSince = 0f;
	}

	private bool CreateLoading()
	{
		if (Controllers.visorUIController == null) return false;
		Visor.Visor visor = Controllers.visorUIController.visor;
		if (visor == null || visor.loadingScreenPrefab == null) return false;
		_loading = new GameObject("PlayerLoading", typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
		DontDestroyOnLoad(_loading);
		Canvas canvas = _loading.GetComponent<Canvas>();
		canvas.renderMode = RenderMode.ScreenSpaceOverlay;
		canvas.sortingOrder = 32000;
		// same scaling as the game's loading canvas
		CanvasScaler scaler = _loading.GetComponent<CanvasScaler>();
		CanvasScaler model = visor.loadingScreenCanvas.GetComponent<CanvasScaler>();
		if (model != null)
		{
			scaler.uiScaleMode = model.uiScaleMode;
			scaler.referenceResolution = model.referenceResolution;
			scaler.screenMatchMode = model.screenMatchMode;
			scaler.matchWidthOrHeight = model.matchWidthOrHeight;
			scaler.scaleFactor = model.scaleFactor;
			scaler.referencePixelsPerUnit = model.referencePixelsPerUnit;
		}
		_loadingScreen = Instantiate(visor.loadingScreenPrefab, _loading.transform, false).GetComponent<LoadingScreen>();
		_loadingScreen.Setup(shouldFadeIn: true);

		// children of the screen: they follow its fade
		Transform screen = _loadingScreen.transform;
		RectTransform bar = Panel(screen, new Color(1f, 1f, 1f, 0.12f), new Vector2(0.3f, 0.12f), new Vector2(0.7f, 0.132f));
		_loadingFill = Panel(bar, new Color(0.92f, 0.94f, 0.96f, 1f), Vector2.zero, new Vector2(0f, 1f));
		RectTransform text = Child(screen, "Text", new Vector2(0f, 0.14f), new Vector2(1f, 0.19f));
		_loadingText = text.gameObject.AddComponent<TextMeshProUGUI>();
		if (_hud == null)
		{
			foreach (Visor.Hud hud in Resources.FindObjectsOfTypeAll<Visor.Hud>())
			{
				if (hud.gameObject.scene.IsValid()) _hud = hud;
			}
		}
		if (_hud != null && _hud.editLabel != null) _loadingText.font = _hud.editLabel.font;
		_loadingText.fontSize = 30f;
		_loadingText.alignment = TextAlignmentOptions.Center;
		return true;
	}

	private static RectTransform Child(Transform parent, string name, Vector2 min, Vector2 max)
	{
		RectTransform rect = (RectTransform)new GameObject(name, typeof(RectTransform)).transform;
		rect.SetParent(parent, false);
		rect.anchorMin = min;
		rect.anchorMax = max;
		rect.offsetMin = rect.offsetMax = Vector2.zero;
		return rect;
	}

	private static RectTransform Panel(Transform parent, Color color, Vector2 min, Vector2 max)
	{
		RectTransform rect = Child(parent, "Panel", min, max);
		rect.gameObject.AddComponent<Image>().color = color;
		return rect;
	}
}
