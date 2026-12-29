using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Community;

// Changement de monde chez l'hote, et ecran de chargement chez l'invite
public partial class Multiplayer
{
	public static int worldLoads; // incremente par WorldController.RunLoadWorld

	private const byte MsgNewWorld = 7;

	private int _seenLoad;
	private bool _announce;
	private float _announceAt;

	// vrai tant que l'hote n'a pas fini de charger et d'annoncer son nouveau monde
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
		// monde charge et appareils construits, puis 2 s de calme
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
			Debug.Log("[MP] nouveau monde annonce");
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
		Debug.Log("[MP] l'hote a change de monde");
	}

	private GameObject _loading;
	private LoadingScreen _loadingScreen; // le prefab du jeu
	private RectTransform _loadingFill;
	private TextMeshProUGUI _loadingText;
	private float _loadingSince; // dernier progres
	private float _closingSince;

	private void UpdateLoading()
	{
		bool loaded = _expectedWorld != null && LocalCharacter() != null && Controllers.worldController.worldMetaData.filename == _expectedWorld;
		bool busy = _lobby.IsValid() && !IsHost() && (_wantWorld || (_expectedWorld != null && !loaded));
		// sans nouvelles depuis 60 s, on rend la main au joueur
		if (!busy || Time.unscaledTime - _loadingSince > 60f)
		{
			if (_loading == null) return;
			// animation de fin du jeu (LED verte puis fondu)
			if (_closingSince == 0f)
			{
				_closingSince = Time.unscaledTime;
				_loadingScreen.End();
			}
			if (_loadingScreen.isDone || Time.unscaledTime - _closingSince > 10f) DestroyLoading();
			return;
		}
		if (_closingSince != 0f) DestroyLoading();
		if (_loading == null && !CreateLoading()) return;
		float progress = !_wantWorld ? 1f : _incoming == null ? 0f : (float)_received / _incoming.Length;
		_loadingFill.anchorMax = new Vector2(progress, 1f);
		string step = !_wantWorld ? "LOADING WORLD" : _incoming == null ? "WAITING FOR HOST" : "DOWNLOADING WORLD";
		_loadingText.text = step + "  " + Mathf.FloorToInt(progress * 100f) + "%";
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
		// meme mise a l echelle que le canvas de chargement du jeu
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

		// enfants de l ecran : ils suivent son fondu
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
