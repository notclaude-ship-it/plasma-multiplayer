using System;
using System.Collections.Generic;
using HarmonyLib;
using Steamworks;
using UnityEngine;

namespace Community;

// Solid mode interactions: a guest's presses, drags, pointer and typing are replayed by the host
public partial class Multiplayer
{
	private const byte MsgInteract = 10;
	private const int InteractSize = 49; // header, kind, device, component, ray, movement, key, character

	private enum Act : byte { Down, Hold, Up, Point, FocusDown, FocusHold, FocusUp, Key }

	private class Use
	{
		public bool down;
		public bool focused;
		public bool pointing;
		public float downAt;
		public float releaseAt;
		public float lastSeen;
	}

	// guest side
	private static Multiplayer _guest;
	private ComponentHandler _using;
	private ComponentHandler _focused;
	private Vector2 _movement;
	private float _nextHold;
	private float _nextPoint;

	// host side: what each guest is currently holding
	private readonly Dictionary<(ulong, int, int), Use> _uses = new Dictionary<(ulong, int, int), Use>();

	internal static class InteractPatches
	{
		[HarmonyPostfix, HarmonyPatch(typeof(ComponentHandler), "HandleInteractionDown")]
		private static void Down(ComponentHandler __instance, Ray ray)
		{
			if (!Sends(__instance)) return;
			_guest._using = __instance;
			_guest._movement = Vector2.zero;
			_guest.SendUse(Act.Down, __instance, ray);
		}

		[HarmonyPostfix, HarmonyPatch(typeof(ComponentHandler), "HandleInteractionHold")]
		private static void Hold(ComponentHandler __instance, Vector2 movement)
		{
			if (_guest != null && _guest._using == __instance) _guest._movement += movement;
		}

		[HarmonyPostfix, HarmonyPatch(typeof(ComponentHandler), "HandleInteractionUp")]
		private static void Up(ComponentHandler __instance)
		{
			if (_guest == null || _guest._using != __instance) return;
			_guest._using = null;
			if (!Sends(__instance)) return;
			if (_guest._movement != Vector2.zero) _guest.SendUse(Act.Hold, __instance, default(Ray), _guest._movement);
			_guest.SendUse(Act.Up, __instance, default(Ray));
		}

		[HarmonyPostfix, HarmonyPatch(typeof(ComponentHandler), "HandleRaycast")]
		private static void Point(ComponentHandler __instance, Ray ray)
		{
			if (!Sends(__instance) || Time.unscaledTime < _guest._nextPoint) return;
			_guest._nextPoint = Time.unscaledTime + 0.05f;
			_guest.SendUse(Act.Point, __instance, ray);
		}

		[HarmonyPostfix, HarmonyPatch(typeof(ComponentHandler), "HandleFocusDown")]
		private static void FocusDown(ComponentHandler __instance, Ray ray)
		{
			if (!Sends(__instance)) return;
			_guest._focused = __instance;
			_guest.SendUse(Act.FocusDown, __instance, ray);
		}

		[HarmonyPostfix, HarmonyPatch(typeof(ComponentHandler), "HandleFocusUp")]
		private static void FocusUp(ComponentHandler __instance)
		{
			if (_guest == null || _guest._focused != __instance) return;
			_guest._focused = null;
			if (Sends(__instance)) _guest.SendUse(Act.FocusUp, __instance, default(Ray));
		}

		// the keyboard reads the local input: send the result, not the keys
		[HarmonyPostfix, HarmonyPatch(typeof(ComponentHandler), "HandleFocusHold")]
		private static void Type(ComponentHandler __instance)
		{
			if (!Sends(__instance) || (!Input.anyKeyDown && string.IsNullOrEmpty(Input.inputString))) return;
			KeyboardDriver keyboard = Driver(__instance) as KeyboardDriver;
			if (keyboard == null) return;
			KeyCode key = Traverse.Create(keyboard).Field("_pressedKey").GetValue<KeyCode>();
			string text = Traverse.Create(keyboard).Field("_characters").GetValue<string>();
			if (key == KeyCode.None && string.IsNullOrEmpty(text)) return;
			_guest.SendUse(Act.Key, __instance, default(Ray), default(Vector2), key, string.IsNullOrEmpty(text) ? '\0' : text[0]);
		}
	}

	private static ComponentDriver Driver(ComponentHandler component) => Traverse.Create(component).Field("_componentDriver").GetValue<ComponentDriver>();

	private static bool Sends(ComponentHandler component)
	{
		return _guest != null && _guest._lobby.IsValid() && !_guest.IsHost() && component.device != null
			&& _guest._expectedWorld != null && Controllers.worldController.worldMetaData.filename == _guest._expectedWorld;
	}

	private void SendUse(Act act, ComponentHandler component, Ray ray, Vector2 movement = default(Vector2), KeyCode key = KeyCode.None, char character = '\0')
	{
		byte[] data = new byte[InteractSize];
		data[0] = Version;
		data[1] = MsgInteract;
		data[2] = (byte)act;
		Buffer.BlockCopy(new int[] { component.device.guid, component.agentId.guid }, 0, data, 3, 8);
		Buffer.BlockCopy(new float[] { ray.origin.x, ray.origin.y, ray.origin.z, ray.direction.x, ray.direction.y, ray.direction.z, movement.x, movement.y }, 0, data, 11, 32);
		Buffer.BlockCopy(BitConverter.GetBytes((int)key), 0, data, 43, 4);
		Buffer.BlockCopy(BitConverter.GetBytes(character), 0, data, 47, 2);
		SendReliable(SteamMatchmaking.GetLobbyOwner(_lobby).m_SteamID, data);
	}

	// called every frame on the guest: keeps the host informed while something is held
	private void SendHeld()
	{
		_guest = this;
		if (Time.unscaledTime < _nextHold) return;
		_nextHold = Time.unscaledTime + 0.05f;
		if (_using != null && _using.device != null)
		{
			SendUse(Act.Hold, _using, default(Ray), _movement);
			_movement = Vector2.zero;
		}
		if (_focused != null && _focused.device != null) SendUse(Act.FocusHold, _focused, default(Ray));
	}

	private static ComponentHandler FindComponent(int device, int agent)
	{
		Device found = FindDevice(device);
		if (found == null || found.isLoading || !found.isSolid) return null;
		foreach (ComponentHandler component in found.allComponents)
		{
			if (component.agentId.guid == agent) return component;
		}
		return null;
	}

	private void ApplyInteract(ulong sender, byte[] data)
	{
		if (LocalCharacter() == null || data[2] > (byte)Act.Key) return;
		int[] id = new int[2];
		float[] f = new float[8];
		Buffer.BlockCopy(data, 3, id, 0, 8);
		Buffer.BlockCopy(data, 11, f, 0, 32);
		if (Array.Exists(f, Invalid)) return;
		ComponentHandler component = FindComponent(id[0], id[1]);
		if (component == null) return;
		var key = (sender, id[0], id[1]);
		if (!_uses.TryGetValue(key, out Use use)) _uses[key] = use = new Use();
		use.lastSeen = Time.unscaledTime;
		Ray ray = new Ray(new Vector3(f[0], f[1], f[2]), new Vector3(f[3], f[4], f[5]));
		switch ((Act)data[2])
		{
			case Act.Down:
				if (use.down) component.HandleInteractionUp();
				component.HandleInteractionDown(ray);
				use.down = true;
				use.downAt = Time.unscaledTime;
				use.releaseAt = 0f;
				break;
			case Act.Hold:
				if (use.down) component.HandleInteractionHold(Camera.main, new Vector2(f[6], f[7]));
				break;
			case Act.Up:
				// a press must last long enough for the program to see it
				if (use.down) use.releaseAt = Mathf.Max(Time.unscaledTime, use.downAt + 0.1f);
				break;
			case Act.Point:
				component.HandleRaycast(ray);
				use.pointing = true;
				break;
			case Act.FocusDown:
				component.HandleFocusDown(ray);
				use.focused = true;
				break;
			case Act.FocusUp:
				if (use.focused) component.HandleFocusUp();
				use.focused = false;
				break;
			case Act.Key:
				KeyboardDriver keyboard = Driver(component) as KeyboardDriver;
				if (keyboard == null) break;
				char character = BitConverter.ToChar(data, 47);
				Traverse.Create(keyboard).Field("_pressedKey").SetValue((KeyCode)BitConverter.ToInt32(data, 43));
				Traverse.Create(keyboard).Field("_characters").SetValue(character == '\0' ? null : character.ToString());
				break;
		}
	}

	// releases what guests let go of, or stopped reporting (disconnection)
	private void ExpireUses()
	{
		if (_uses.Count == 0) return;
		foreach (var key in new List<(ulong, int, int)>(_uses.Keys))
		{
			Use use = _uses[key];
			bool lost = Time.unscaledTime - use.lastSeen > 0.6f;
			ComponentHandler component = FindComponent(key.Item2, key.Item3);
			if (component == null)
			{
				_uses.Remove(key);
				continue;
			}
			if (use.down && (lost || (use.releaseAt > 0f && Time.unscaledTime >= use.releaseAt)))
			{
				component.HandleInteractionUp();
				use.down = false;
				use.releaseAt = 0f;
			}
			if (!lost) continue;
			if (use.focused) component.HandleFocusUp();
			// a ray that hits nothing switches the pointer off
			if (use.pointing) component.CanHandleRaycast(new Ray(Vector3.up * 100000f, Vector3.up));
			_uses.Remove(key);
		}
	}
}
