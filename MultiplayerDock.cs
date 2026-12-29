using System;
using System.Collections.Generic;
using HarmonyLib;
using Steamworks;
using UnityEngine;

namespace Community;

// Docking stations: the guest docks on its own screen, the host marks the station as occupied
// and feeds it the guest's keys instead of its own
public partial class Multiplayer
{
	private const byte MsgDock = 11;
	private const int DockSize = 12; // header, device, component, keys
	private const ushort Undocked = 0xFFFF;

	private static readonly string[] DockButtons = { "MoveForward", "MoveBackward", "MoveLeft", "MoveRight", "DockAction1", "DockAction2", "DockAction3", "DockAction4", "DockActionSpace", "DockActionC" };

	private class DockedGuest
	{
		public ulong id;
		public ComponentHandler component;
		public Agent agent;
		public int keys;
		public int pressed; // keeps a short press until the station has read it
		public float lastSeen;
	}

	// guest side
	private ComponentHandler _dockedAt;
	private int _dockKeys;
	private float _nextDock;

	// host side
	private readonly Dictionary<(ulong, int, int), DockedGuest> _docks = new Dictionary<(ulong, int, int), DockedGuest>();

	private DockedGuest GuestDock(ComponentHandler component)
	{
		foreach (DockedGuest dock in _docks.Values)
		{
			if (dock.component == component) return dock;
		}
		return null;
	}

	// called every frame on the guest
	private void SendDock()
	{
		WorldController world = Controllers.worldController;
		ComponentHandler now = world.isPlayerDocked ? world.dockedComponent : null;
		if (_dockedAt != null && _dockedAt != now) SendDockState(_dockedAt, Undocked);
		bool changed = now != _dockedAt;
		_dockedAt = now;
		if (now == null || now.device == null) return;
		ComponentDriver driver = Driver(now);
		if (driver == null || driver.agent == null) return;
		int keys = 0;
		for (int i = 0; i < DockButtons.Length; i++)
		{
			if (driver.agent.inputHandler.buttonValues.TryGetValue(DockButtons[i], out var state) && state.current) keys |= 1 << i;
		}
		if (!changed && keys == _dockKeys && Time.unscaledTime < _nextDock) return;
		_dockKeys = keys;
		_nextDock = Time.unscaledTime + 0.1f;
		SendDockState(now, (ushort)keys);
	}

	private void SendDockState(ComponentHandler component, ushort keys)
	{
		if (component == null || component.device == null) return;
		SendDockMessage(SteamMatchmaking.GetLobbyOwner(_lobby).m_SteamID, component, keys);
	}

	private void SendDockMessage(ulong target, ComponentHandler component, ushort keys)
	{
		byte[] data = new byte[DockSize];
		data[0] = Version;
		data[1] = MsgDock;
		Buffer.BlockCopy(new int[] { component.device.guid, component.agentId.guid }, 0, data, 2, 8);
		Buffer.BlockCopy(BitConverter.GetBytes(keys), 0, data, 10, 2);
		SendReliable(target, data);
	}

	private void ApplyDock(ulong sender, byte[] data)
	{
		if (LocalCharacter() == null) return;
		int device = BitConverter.ToInt32(data, 2), agent = BitConverter.ToInt32(data, 6);
		ushort keys = BitConverter.ToUInt16(data, 10);
		if (!IsHost())
		{
			// the program of the station ejects us
			WorldController world = Controllers.worldController;
			if (world.isPlayerDocked && world.dockedComponent.device.guid == device && world.dockedComponent.agentId.guid == agent) world.shouldPlayerUndock = true;
			return;
		}
		var key = (sender, device, agent);
		if (keys == Undocked)
		{
			RemoveDock(key);
			return;
		}
		if (!_docks.TryGetValue(key, out DockedGuest dock))
		{
			ComponentHandler component = FindComponent(device, agent);
			if (component == null || !(Driver(component) is DockingStationCommonDriver driver) || driver.agent == null) return;
			_docks[key] = dock = new DockedGuest { id = sender, component = component, agent = driver.agent };
		}
		dock.pressed |= keys & ~dock.keys;
		dock.keys = keys;
		dock.lastSeen = Time.unscaledTime;
	}

	private void RemoveDock((ulong, int, int) key)
	{
		if (!_docks.TryGetValue(key, out DockedGuest dock)) return;
		_docks.Remove(key);
		if (dock.component != null) dock.agent.inputHandler.Reset();
	}

	// frees the station of a guest that stopped reporting (disconnection, device removed)
	private void ExpireDocks()
	{
		if (_docks.Count == 0) return;
		foreach (var key in new List<(ulong, int, int)>(_docks.Keys))
		{
			DockedGuest dock = _docks[key];
			if (dock.component == null || !_members.Contains(dock.id) || Time.unscaledTime - dock.lastSeen > 1f) RemoveDock(key);
		}
	}

	internal static class DockPatches
	{
		// the station recomputes this every tick from the local player only
		[HarmonyPostfix, HarmonyPatch(typeof(DockingStationCommonDriver), "UpdateConcreteProperties")]
		private static void Occupied(DockingStationCommonDriver __instance)
		{
			if (Instance == null || !Instance._lobby.IsValid() || Instance.GuestDock(__instance.component) == null) return;
			Traverse.Create(__instance).Field("_isDockedProperty").GetValue<AgentProperty>().SetValueBoolean(true);
		}

		[HarmonyPrefix, HarmonyPatch(typeof(Agent.InputHandler), "Process")]
		private static bool Keys(Agent.InputHandler __instance)
		{
			if (Instance == null || !Instance._lobby.IsValid()) return true;
			foreach (DockedGuest dock in Instance._docks.Values)
			{
				if (dock.component == null || dock.agent.inputHandler != __instance) continue;
				int keys = dock.keys | dock.pressed;
				dock.pressed = 0;
				for (int i = 0; i < DockButtons.Length; i++)
				{
					if (!__instance.buttonValues.TryGetValue(DockButtons[i], out var state)) continue;
					state.previous = state.current;
					state.current = (keys & (1 << i)) != 0;
				}
				return false;
			}
			return true;
		}

		// an "Undock" from the station's program concerns whoever sits there, not always the host
		[HarmonyPrefix, HarmonyPatch(typeof(DockingStationCommonDriver), "RunCommand")]
		private static bool Eject(DockingStationCommonDriver __instance, int commandId)
		{
			if (commandId != 1 || Instance == null || !Instance._lobby.IsValid() || !Instance.IsHost()) return true;
			DockedGuest dock = Instance.GuestDock(__instance.component);
			if (dock == null) return true;
			Instance.SendDockMessage(dock.id, __instance.component, 0);
			return Controllers.worldController.dockedComponent == __instance.component;
		}
	}
}
