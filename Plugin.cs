using System.Collections;
using System.Collections.Generic;
using BepInEx;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace Community;

[BepInPlugin("community.plasma.multiplayer", "Plasma Multiplayer", "0.12.2")]
public class Plugin : BaseUnityPlugin
{
	private void Awake()
	{
		Harmony.CreateAndPatchAll(typeof(Patches));
		Harmony.CreateAndPatchAll(typeof(Multiplayer.InteractPatches));
		Harmony.CreateAndPatchAll(typeof(Multiplayer.DockPatches));
		Harmony.CreateAndPatchAll(typeof(Multiplayer.MountPatches));
		Harmony.CreateAndPatchAll(typeof(Multiplayer.HoldPatches));
		Harmony.CreateAndPatchAll(typeof(Multiplayer.AuthorityPatches));
		Harmony.CreateAndPatchAll(typeof(VoiceSettings));
		Harmony.CreateAndPatchAll(typeof(Visor.DebugPanel));
	}
}

internal static class Patches
{
	// world received from the host, loaded by the next CreateWorld
	public static string receivedWorldToLoad;

	[HarmonyPostfix, HarmonyPatch(typeof(SteamController), "Init")]
	private static void SteamInit(SteamController __instance)
	{
		if (Traverse.Create(__instance).Field("_initialized").GetValue<bool>() && __instance.GetComponent<Multiplayer>() == null) __instance.gameObject.AddComponent<Multiplayer>();
	}

	[HarmonyPrefix, HarmonyPatch(typeof(WorldController), "RunLoadWorld")]
	private static void CountLoad() => Multiplayer.worldLoads++;

	[HarmonyPrefix, HarmonyPatch(typeof(WorldController), "CreateWorld")]
	private static bool CreateWorld(WorldController __instance, ref IEnumerator __result)
	{
		if (receivedWorldToLoad == null) return true;
		__result = LoadReceived(__instance);
		return false;
	}

	private static IEnumerator LoadReceived(WorldController world)
	{
		GlobalControllers.storageController.PrepareForWorldLoading(receivedWorldToLoad, WorldController.WorldTypes.Temporary, theFirstWorldToLoad: false);
		receivedWorldToLoad = null;
		world.deviceWantsToCreateWorld = false;
		yield break;
	}

	[HarmonyPrefix, HarmonyPatch(typeof(VFXController), "UpdateOutlineCommandBuffer")]
	private static void DropDestroyedRenderers(VFXController __instance)
	{
		Traverse.Create(__instance).Field("outlineRenderers").GetValue<List<MeshRenderer>>()?.RemoveAll(r => r == null);
	}

	[HarmonyPrefix, HarmonyPatch(typeof(Visor.PauseMenu), "Show")]
	private static void MenuButtons(Visor.PauseMenu __instance)
	{
		Visor.DebugPanel.Attach(__instance);
		Multiplayer.AddMenuButton(__instance);
		Multiplayer.LayoutMenu(__instance);
	}

	// the background keeps its aspect ratio and fills the screen (the excess is cropped)
	[HarmonyPostfix, HarmonyPatch(typeof(LoadingScreen), "Awake")]
	private static void CoverBackground(LoadingScreen __instance)
	{
		Image source = __instance.GetComponent<Image>();
		if (source == null || source.sprite == null || source.type == Image.Type.Tiled) return;
		Sprite sprite = source.sprite;
		GameObject copy = new GameObject("Background", typeof(RectTransform));
		copy.layer = __instance.gameObject.layer;
		copy.transform.SetParent(__instance.transform, false);
		copy.transform.SetAsFirstSibling();
		Image image = copy.AddComponent<Image>();
		image.sprite = sprite;
		image.color = source.color;
		image.material = source.material;
		AspectRatioFitter fitter = copy.AddComponent<AspectRatioFitter>();
		fitter.aspectRatio = sprite.rect.width / sprite.rect.height;
		fitter.aspectMode = AspectRatioFitter.AspectMode.EnvelopeParent;
		source.enabled = false;
	}
}

internal static class WorldExtensions
{
	// stop targeting and outlining a device that is about to be replaced
	public static void ForgetTarget(this WorldController world, Device device)
	{
		Traverse t = Traverse.Create(world);
		Traverse current = t.Field("_targetInfo");
		Traverse previous = t.Field("_previousTargetInfo");
		var a = current.GetValue<WorldController.TargetInfo>();
		if (a == null || (a.device != device && previous.GetValue<WorldController.TargetInfo>().device != device)) return;
		GraphicsControllers.vfxController.SetOutlineEnabled(value: false);
		GraphicsControllers.vfxController.UpdateOutline(null);
		GraphicsControllers.vfxController.AuraOff();
		GraphicsControllers.vfxController.UpdateTreeLine(null);
		current.SetValue(new WorldController.TargetInfo());
		previous.SetValue(new WorldController.TargetInfo());
	}

	// each guest player numbers its devices in its own block
	public static void ReserveDeviceIds(this WorldController world, int slot)
	{
		Traverse t = Traverse.Create(world);
		int highest = t.Field("_uniqueDeviceID").GetValue<int>();
		foreach (int key in t.Field("_devices").GetValue<Dictionary<int, Device>>().Keys) highest = System.Math.Max(highest, key);
		t.Field("_uniqueDeviceID").SetValue((highest / 1000000 + 1 + slot) * 1000000);
	}
}
