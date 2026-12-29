using System.Collections.Generic;
using UnityEngine;

namespace Community;

// received objects glide toward a predicted position instead of teleporting
public partial class Multiplayer
{
	private struct Target
	{
		public Vector3 position;
		public Vector3 velocity;
		public Quaternion rotation;
		public float time;
	}

	private readonly Dictionary<int, Target> _targets = new Dictionary<int, Target>();

	private void SetTarget(int guid, Vector3 position, Quaternion rotation, Vector3? velocity = null)
	{
		Vector3 speed = velocity ?? Vector3.zero;
		if (velocity == null && _targets.TryGetValue(guid, out Target previous))
		{
			float elapsed = Time.unscaledTime - previous.time;
			if (elapsed > 0.02f && elapsed < 0.5f) speed = (position - previous.position) / elapsed;
		}
		_targets[guid] = new Target { position = position, velocity = speed, rotation = rotation, time = Time.unscaledTime };
	}

	private void FixedUpdate()
	{
		if (LocalCharacter() == null) return;
		SimulateRemotePhysics();
		FollowPoses();
		if (_targets.Count == 0) return;
		float blend = 1f - Mathf.Exp(-15f * Time.fixedDeltaTime);
		foreach (int guid in new List<int>(_targets.Keys))
		{
			Target target = _targets[guid];
			float age = Time.unscaledTime - target.time;
			Device device = FindDevice(guid);
			if (age > 0.5f || HeldLocally(guid) || guid == _grabbed || device == null || device.isLoading || !device.isSolid || device.rootComponent == null)
			{
				_targets.Remove(guid);
				continue;
			}
			ArticulationBody body = device.rootComponent.baseSubComponent.articulationBody;
			if (body == null) continue;
			// prediction: extend the movement, up to 150 ms
			Vector3 goal = target.position + target.velocity * Mathf.Min(age, 0.15f);
			Vector3 position = device.rootComponent.livePosition;
			Quaternion rotation = device.rootComponent.liveRotation;
			float distance = Vector3.Distance(position, goal);
			// already in place and still: leave physics alone
			if (distance < 0.02f && target.velocity.sqrMagnitude < 0.0025f && Quaternion.Angle(rotation, target.rotation) < 1f) continue;
			float k = distance > 3f ? 1f : blend;
			body.TeleportRoot(Vector3.Lerp(position, goal, k), Quaternion.Slerp(rotation, target.rotation, k));
			body.velocity = target.velocity;
			body.angularVelocity = Vector3.zero;
			body.WakeUp();
		}
	}
}
