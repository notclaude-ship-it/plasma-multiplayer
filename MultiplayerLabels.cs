using System.Collections.Generic;
using Steamworks;
using UnityEngine;

namespace Community;

// Nom des joueurs distants : un element de la liste des composants d'un controller,
// avec la photo de profil Steam a la place de l'icone
public partial class Multiplayer
{
	private Visor.Hud _hud;
	private readonly Dictionary<ulong, Sprite> _avatars = new Dictionary<ulong, Sprite>();

	private void LateUpdate()
	{
		UpdateList();
		UpdateLoading();
		Camera camera = LocalCharacter() == null ? null : Controllers.worldController.currentCamera;
		foreach (KeyValuePair<ulong, Remote> pair in _remotes)
		{
			Remote remote = pair.Value;
			if (remote.body == null || camera == null)
			{
				if (remote.label != null) remote.label.gameObject.SetActive(false);
				continue;
			}
			if (remote.label == null) remote.label = CreateLabel(pair.Key);
			if (remote.label == null) continue;
			Vector3 screen = camera.WorldToScreenPoint(remote.body.transform.position + Vector3.up * 0.5f);
			remote.label.gameObject.SetActive(screen.z > 0f);
			if (screen.z <= 0f) continue;
			ShowAvatar(pair.Key, remote.label);
			Canvas canvas = remote.label.parent.GetComponent<Canvas>();
			Camera uiCamera = canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
			if (RectTransformUtility.ScreenPointToWorldPointInRectangle((RectTransform)canvas.transform, screen, uiCamera, out Vector3 point))
			{
				remote.label.position = point;
			}
		}
	}

	private RectTransform CreateLabel(ulong id)
	{
		if (!FindUI(out Canvas root, out Visor.ProcessorUI ui)) return null;
		RectTransform rect = CreateItem(id, root.transform, root, ui, out Vector2 size);
		Debug.Log("[MP] label cree, taille " + size + " canvas " + root.name + " " + root.renderMode);
		return rect;
	}

	private bool FindUI(out Canvas root, out Visor.ProcessorUI ui)
	{
		root = null;
		ui = null;
		if (_hud == null)
		{
			foreach (Visor.Hud hud in Resources.FindObjectsOfTypeAll<Visor.Hud>())
			{
				if (hud.gameObject.scene.IsValid()) _hud = hud;
			}
		}
		if (_hud == null || _hud.editLabel == null) return false;
		Canvas[] canvases = _hud.editLabel.GetComponentsInParent<Canvas>(true);
		if (canvases.Length == 0) return false;
		root = canvases[canvases.Length - 1];
		foreach (Visor.ProcessorUI candidate in Resources.FindObjectsOfTypeAll<Visor.ProcessorUI>())
		{
			if (candidate.itemPrefab != null) ui = candidate;
		}
		return ui != null;
	}

	private RectTransform CreateItem(ulong id, Transform parent, Canvas root, Visor.ProcessorUI ui, out Vector2 size)
	{
		GameObject copy = Instantiate(ui.itemPrefab, parent, false);
		copy.name = "RemotePlayerLabel";
		copy.SetActive(true);
		foreach (Transform child in copy.GetComponentsInChildren<Transform>(true)) child.gameObject.layer = root.gameObject.layer;
		Visor.ProcessorLibraryItem item = copy.GetComponent<Visor.ProcessorLibraryItem>();
		Holder.SketchColorTheme theme = Holder.instance.sketchColorThemes[AgentGestalt.ComponentCategories.Behavior];
		item.backgroundHighlightedMapper.normalColor = theme.normal;
		item.iconBackgroundNormalMapper.normalColor = theme.normal;
		item.iconHighlightedMapper.normalColor = theme.normal;
		item.multiIconHighlightedMapper.gameObject.SetActive(false);
		// la photo ne doit pas etre teintee par le theme
		foreach (var mapper in item.icon.GetComponents<UIImageColorMapper>()) DestroyImmediate(mapper);
		UIColorMapperController colors = copy.GetComponent<UIColorMapperController>();
		colors.GatherMappers();
		colors.ApplyMapper("Normal", force: true);
		item.icon.sprite = null;
		item.icon.color = Color.clear;
		item.label.richText = false;
		item.label.text = SteamFriends.GetFriendPersonaName(new CSteamID(id)).ToUpperInvariant();
		item.enabled = false;

		RectTransform rect = (RectTransform)copy.transform;
		size = ui.thisControllerItem != null ? ((RectTransform)ui.thisControllerItem.transform).rect.size : rect.rect.size;
		if (size.x < 1f || size.y < 1f) size = rect.rect.size;
		rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 0.5f);
		rect.pivot = new Vector2(0.5f, 0f);
		rect.sizeDelta = size;
		CanvasGroup group = copy.GetComponent<CanvasGroup>();
		if (group == null) group = copy.AddComponent<CanvasGroup>();
		group.alpha = 1f;
		group.blocksRaycasts = false;
		group.interactable = false;
		return rect;
	}

	// Steam charge la photo en differe : on reessaie tant qu'elle n'est pas la
	private void ShowAvatar(ulong id, RectTransform label)
	{
		Visor.ProcessorLibraryItem item = label.GetComponent<Visor.ProcessorLibraryItem>();
		if (item.icon.sprite != null) return;
		if (!_avatars.TryGetValue(id, out Sprite avatar))
		{
			int image = SteamFriends.GetLargeFriendAvatar(new CSteamID(id));
			if (image <= 0 || !SteamUtils.GetImageSize(image, out uint width, out uint height)) return;
			byte[] pixels = new byte[width * height * 4];
			if (!SteamUtils.GetImageRGBA(image, pixels, pixels.Length)) return;
			// Steam donne les lignes de haut en bas, Unity les attend de bas en haut
			byte[] flipped = new byte[pixels.Length];
			int row = (int)width * 4;
			for (int y = 0; y < height; y++) System.Buffer.BlockCopy(pixels, y * row, flipped, ((int)height - 1 - y) * row, row);
			Texture2D texture = new Texture2D((int)width, (int)height, TextureFormat.RGBA32, false);
			texture.LoadRawTextureData(flipped);
			texture.Apply();
			avatar = Sprite.Create(texture, new Rect(0f, 0f, width, height), new Vector2(0.5f, 0.5f));
			_avatars[id] = avatar;
		}
		item.icon.sprite = avatar;
		item.icon.color = Color.white;
		item.icon.preserveAspect = true;
	}
}
