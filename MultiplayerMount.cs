using System;
using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using Steamworks;
using UnityEngine;

namespace Community;

// Player connectors: when a guest wears a device, the host mounts the real one on a point that
// follows the guest, and drives it with the guest's keys
public partial class Multiplayer
{
	private const byte MsgMount = 12;
	private const int MountSize = 44; // header, device, component, flags, keys, scroll, pose
	private const int MountOrderSize = 11; // header, device, component, order
	private const byte Mounted = 1, InControl = 2;
	private const byte OrderUnmount = 1, OrderTakeControl = 2, OrderReleaseControl = 3;

	private static readonly string[] MountButtons = { "MountActionLeft", "MountActionRight", "MountAction1", "MountAction2", "MountAction3", "MountAction4" };

	private class GuestMount
	{
		public Device device;
		public ComponentHandler component;
		public Agent agent;
		public Transform point;
		public Vector3 position;
		public Quaternion rotation;
		public bool control;
		public int keys, pressed;
		public float scroll, lastSeen;
	}

	// guest side
	private ComponentHandler _wearing;
	private int _wornGuid = -1, _droppedGuid = -1;
	private float _droppedUntil, _nextMount, _scroll;
	private int _mountState;

	// host side
	private readonly Dictionary<ulong, GuestMount> _mounts = new Dictionary<ulong, GuestMount>();

	// our own worn device: the host's copy of it must not move ours
	private bool WornLocally(int guid)
	{
		return guid == _wornGuid || (guid == _droppedGuid && Time.unscaledTime < _droppedUntil);
	}

	private bool WornByGuest(int guid)
	{
		foreach (GuestMount mount in _mounts.Values)
		{
			if (mount.device != null && mount.device.guid == guid) return true;
		}
		return false;
	}

	private GuestMount MountOf(ComponentHandler component)
	{
		foreach (GuestMount mount in _mounts.Values)
		{
			if (mount.component == component) return mount;
		}
		return null;
	}

	// called every frame on the guest
	private void SendMount()
	{
		WorldController world = Controllers.worldController;
		ComponentHandler now = world.isDeviceMounted ? world.mountedComponent : null;
		if (_wearing != now && _wornGuid >= 0)
		{
			if (_wearing != null) SendMountState(_wearing, 0, 0, 0f);
			_droppedGuid = _wornGuid;
			_droppedUntil = Time.unscaledTime + 1f;
			_wornGuid = -1;
		}
		_wearing = now;
		if (now == null || now.device == null) return;
		_wornGuid = now.device.guid;
		int keys = 0;
		Agent agent = Driver(now)?.agent;
		if (world.isMountInControl && agent != null)
		{
			for (int i = 0; i < MountButtons.Length; i++)
			{
				if (agent.inputHandler.buttonValues.TryGetValue(MountButtons[i], out var state) && state.current) keys |= 1 << i;
			}
			if (agent.inputHandler.scrollValue != 0f) _scroll = agent.inputHandler.scrollValue;
		}
		int flags = Mounted | (world.isMountInControl ? InControl : 0);
		if (flags << 8 == (_mountState & 0xFF00) && keys == (_mountState & 0xFF) && Time.unscaledTime < _nextMount) return;
		_mountState = flags << 8 | keys;
		_nextMount = Time.unscaledTime + 0.05f;
		SendMountState(now, (byte)flags, (byte)keys, _scroll);
		_scroll = 0f;
	}

	private void SendMountState(ComponentHandler component, byte flags, byte keys, float scroll)
	{
		if (component.device == null) return;
		Transform point = Controllers.worldController.character.deviceMountPoint.transform;
		Vector3 p = point.position;
		Quaternion r = point.rotation;
		byte[] data = new byte[MountSize];
		data[0] = Version;
		data[1] = MsgMount;
		Buffer.BlockCopy(new int[] { component.device.guid, component.agentId.guid }, 0, data, 2, 8);
		data[10] = flags;
		data[11] = keys;
		Buffer.BlockCopy(new float[] { scroll, p.x, p.y, p.z, r.x, r.y, r.z, r.w }, 0, data, 12, 32);
		SendReliable(SteamMatchmaking.GetLobbyOwner(_lobby).m_SteamID, data);
	}

	private void SendMountOrder(GuestMount mount, byte order)
	{
		foreach (KeyValuePair<ulong, GuestMount> pair in _mounts)
		{
			if (pair.Value != mount) continue;
			byte[] data = new byte[MountOrderSize];
			data[0] = Version;
			data[1] = MsgMount;
			Buffer.BlockCopy(new int[] { mount.device.guid, mount.component.agentId.guid }, 0, data, 2, 8);
			data[10] = order;
			SendReliable(pair.Key, data);
		}
	}

	private void ApplyMount(ulong sender, byte[] data)
	{
		if (LocalCharacter() == null) return;
		WorldController world = Controllers.worldController;
		int guid = BitConverter.ToInt32(data, 2), agentGuid = BitConverter.ToInt32(data, 6);
		if (!IsHost())
		{
			// the program of the connector asks for something
			if (data.Length != MountOrderSize || !world.isDeviceMounted || world.mountedComponent.device.guid != guid) return;
			if (data[10] == OrderUnmount) world.shouldUnmountDevice = true;
			else if (data[10] == OrderTakeControl) world.shouldMountTakeControl = true;
			else if (data[10] == OrderReleaseControl) world.shouldMountReleaseControl = true;
			return;
		}
		if (data.Length != MountSize) return;
		_mounts.TryGetValue(sender, out GuestMount mount);
		if ((data[10] & Mounted) == 0)
		{
			if (mount != null) StartCoroutine(Unmount(sender));
			return;
		}
		float[] v = new float[8];
		Buffer.BlockCopy(data, 12, v, 0, 32);
		if (Array.Exists(v, f => float.IsNaN(f) || float.IsInfinity(f))) return;
		Vector3 position = new Vector3(v[1], v[2], v[3]);
		Quaternion rotation = new Quaternion(v[4], v[5], v[6], v[7]);
		if (mount == null)
		{
			ComponentHandler component = FindComponent(guid, agentGuid);
			if (component == null) return;
			Device device = component.device;
			if (!device.isSolid || device.isMounted || !device.CanBeMounted()) return;
			Transform point = new GameObject("GuestMountPoint").transform;
			point.SetPositionAndRotation(position, rotation);
			// mounting must not hand control to the host's own player
			bool take = world.shouldMountTakeControl, release = world.shouldMountReleaseControl;
			mount = _mounts[sender] = new GuestMount { device = device, component = component, agent = Driver(component)?.agent, point = point };
			device.Mount(component, point);
			world.shouldMountTakeControl = take;
			world.shouldMountReleaseControl = release;
		}
		mount.position = position;
		mount.rotation = rotation;
		mount.pressed |= data[11] & ~mount.keys;
		mount.keys = data[11];
		if (v[0] != 0f) mount.scroll = v[0];
		mount.lastSeen = Time.unscaledTime;
		bool control = (data[10] & InControl) != 0;
		if (control == mount.control) return;
		mount.control = control;
		if (control) mount.component.HandleMountTakesControl();
		else mount.component.HandleMountReleaseControl();
	}

	// called every frame on the host
	private void UpdateMounts()
	{
		if (_mounts.Count == 0) return;
		foreach (ulong id in new List<ulong>(_mounts.Keys))
		{
			GuestMount mount = _mounts[id];
			if (mount.device == null || mount.component == null)
			{
				_mounts.Remove(id);
				continue;
			}
			if (!_members.Contains(id) || Time.unscaledTime - mount.lastSeen > 1.5f)
			{
				StartCoroutine(Unmount(id));
				continue;
			}
			float t = 1f - Mathf.Exp(-25f * Time.deltaTime);
			mount.point.SetPositionAndRotation(Vector3.Lerp(mount.point.position, mount.position, t), Quaternion.Slerp(mount.point.rotation, mount.rotation, t));
			foreach (ComponentHandler item in mount.device.allComponentsHierarchy) item.OverrideInterpolationTransforms();
			mount.device.SimulateMountedPhysics(Time.deltaTime);
		}
	}

	// detaches the device and leaves it in front of where the guest is
	private void Detach(GuestMount mount)
	{
		if (mount.control && mount.component.ShouldMountReleaseControlOnUnmount()) mount.component.HandleMountReleaseControl();
		if (mount.agent != null) mount.agent.inputHandler.Reset();
		// the game drops the device relative to the host's player: move it next to the guest
		Transform host = Controllers.worldController.character.deviceMountPoint.transform;
		Vector3 shift = mount.point.forward - mount.point.right * 0.5f - (host.forward - host.right * 0.5f);
		mount.device.UnmountPhaseOne();
		mount.device.rootComponent.wireframePosition += shift;
		foreach (ComponentHandler item in mount.device.allComponentsHierarchy) item.UpdateTransforms();
		Destroy(mount.point.gameObject, 1f);
	}

	private static void Settle(Device device)
	{
		if (!device.CheckComponentsInterpenetrating()) device.UnmountPhaseTwo();
		else device.UnmountStayWireframe();
	}

	private IEnumerator Unmount(ulong id)
	{
		if (!_mounts.TryGetValue(id, out GuestMount mount)) yield break;
		_mounts.Remove(id);
		if (mount.device == null || mount.component == null) yield break;
		Detach(mount);
		yield return new WaitForSeconds(0.1f);
		if (mount.device != null) Settle(mount.device);
	}

	// leaving the lobby: coroutines are stopped, so finish at once
	private void DropGuestMounts()
	{
		foreach (GuestMount mount in _mounts.Values)
		{
			if (mount.device == null || mount.component == null || LocalCharacter() == null) continue;
			Detach(mount);
			Settle(mount.device);
		}
		_mounts.Clear();
		_wearing = null;
		_wornGuid = -1;
	}

	internal static class MountPatches
	{
		[HarmonyPrefix, HarmonyPatch(typeof(Agent.InputHandler), "Process")]
		private static bool Keys(Agent.InputHandler __instance)
		{
			if (Instance == null || !Instance._lobby.IsValid()) return true;
			foreach (GuestMount mount in Instance._mounts.Values)
			{
				if (mount.component == null || mount.agent == null || mount.agent.inputHandler != __instance) continue;
				int keys = mount.keys | mount.pressed;
				mount.pressed = 0;
				for (int i = 0; i < MountButtons.Length; i++)
				{
					if (!__instance.buttonValues.TryGetValue(MountButtons[i], out var state)) continue;
					state.previous = state.current;
					state.current = (keys & (1 << i)) != 0;
				}
				__instance.scrollValue = mount.scroll;
				mount.scroll = 0f;
				return false;
			}
			return true;
		}

		// the program changes the control of a guest's connector: tell the guest, not the host's player
		[HarmonyPrefix, HarmonyPatch(typeof(PlayerConnectorAgent), "HandleControlled")]
		private static bool Controlled(PlayerConnectorAgent __instance, AgentProperty property)
		{
			if (Instance == null || !Instance._lobby.IsValid()) return true;
			foreach (GuestMount mount in Instance._mounts.Values)
			{
				if (mount.agent != __instance) continue;
				bool wanted = property.GetValueBoolean();
				if (wanted != mount.control) Instance.SendMountOrder(mount, wanted ? OrderTakeControl : OrderReleaseControl);
				return false;
			}
			return true;
		}

		[HarmonyPrefix, HarmonyPatch(typeof(PlayerConnectorDriver), "RunCommand")]
		private static bool Disconnect(PlayerConnectorDriver __instance, int commandId)
		{
			if (commandId != 1 || Instance == null || !Instance._lobby.IsValid() || !Instance.IsHost()) return true;
			GuestMount mount = Instance.MountOf(__instance.component);
			if (mount == null) return true;
			Instance.SendMountOrder(mount, OrderUnmount);
			return false;
		}
	}
}
