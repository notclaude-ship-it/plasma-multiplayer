using System.Collections.Generic;
using UnityEngine;

namespace Community;

// Guest side: play the host's samples 100 ms late and interpolate between two of them,
// so a moving part keeps a steady speed instead of rushing toward the latest packet
public partial class Multiplayer
{
	private const float PlayDelay = 0.1f;

	private class Track
	{
		private readonly List<(float time, float[] values)> _samples = new List<(float, float[])>();

		public float LastTime => _samples[_samples.Count - 1].time;

		public void Add(float time, float[] values)
		{
			if (_samples.Count > 0)
			{
				(float time, float[] values) last = _samples[_samples.Count - 1];
				// unreliable channel: drop late packets; restart if the shape changed or the clock jumped
				if (last.values.Length != values.Length || Mathf.Abs(time - last.time) > 5f) _samples.Clear();
				else if (time <= last.time) return;
				// nothing is sent at rest: do not stretch the new movement over the whole pause
				else if (time - last.time > 0.2f) _samples.Add((time - 0.05f, last.values));
			}
			_samples.Add((time, values));
			if (_samples.Count > 16) _samples.RemoveAt(0);
		}

		// the two samples around the given time, and how far we are between them
		public void Get(float time, out float[] from, out float[] to, out float t, out float span)
		{
			int i = _samples.Count - 1;
			while (i > 0 && _samples[i - 1].time >= time) i--;
			(float time, float[] values) b = _samples[i];
			(float time, float[] values) a = i > 0 ? _samples[i - 1] : b;
			from = a.values;
			to = b.values;
			span = b.time - a.time;
			t = span > 0f ? Mathf.Clamp01((time - a.time) / span) : 1f;
			// past the last sample: hold it, at zero speed
			if (time >= b.time) span = 0f;
		}
	}

	private readonly Dictionary<int, Track> _poseTracks = new Dictionary<int, Track>();
	private float _clockOffset; // host clock minus ours

	// everything received about the movement of a world, or timed with the clock of a host
	private void ResetTracks()
	{
		_poseTracks.Clear();
		_jointTracks.Clear();
		_held.Clear();
		_heldSpeeds.Clear();
		_clockOffset = 0f;
	}

	private void SyncClock(float hostTime)
	{
		float offset = hostTime - Time.unscaledTime;
		_clockOffset = Mathf.Abs(offset - _clockOffset) > 0.5f ? offset : Mathf.Lerp(_clockOffset, offset, 0.02f);
	}

	// fixedUnscaledTime advances at every physics step, unscaledTime only once per frame
	private float PlayTime => Time.fixedUnscaledTime + _clockOffset - PlayDelay;

	private void FollowPoses()
	{
		if (_poseTracks.Count == 0) return;
		float now = PlayTime;
		foreach (int guid in new List<int>(_poseTracks.Keys))
		{
			Track track = _poseTracks[guid];
			Device device = FindDevice(guid);
			if (now - track.LastTime > PoseTimeout || HeldLocally(guid) || device == null || device.isLoading || !device.isSolid || device.rootComponent == null)
			{
				_poseTracks.Remove(guid);
				continue;
			}
			ArticulationBody body = device.rootComponent.baseSubComponent.articulationBody;
			if (body == null) continue;
			track.Get(now, out float[] a, out float[] b, out float t, out float span);
			Vector3 from = new Vector3(a[0], a[1], a[2]), to = new Vector3(b[0], b[1], b[2]);
			Vector3 position = Vector3.Lerp(from, to, t);
			Quaternion rotation = Quaternion.Slerp(new Quaternion(a[3], a[4], a[5], a[6]), new Quaternion(b[3], b[4], b[5], b[6]), t);
			Vector3 velocity = span > 0f ? (to - from) / span : Vector3.zero;
			// already in place and still: leave physics alone
			if (velocity.sqrMagnitude < 0.0025f && Vector3.Distance(device.rootComponent.livePosition, position) < 0.02f && Quaternion.Angle(device.rootComponent.liveRotation, rotation) < 1f) continue;
			body.TeleportRoot(position, rotation);
			body.velocity = velocity;
			body.angularVelocity = Vector3.zero;
			body.WakeUp();
		}
	}
}
