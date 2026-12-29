using System;
using System.Collections.Generic;
using Steamworks;
using UnityEngine;

namespace Community;

// Paint is sent on its own: repainting must not rebuild the device (wireframe or solid)
public partial class Multiplayer
{
	private const byte MsgPaint = 8;
	private const int PaintSize = 42; // version, type, device, component, two RGBA colors

	private readonly Dictionary<(int, int), (Color, Color)> _paint = new Dictionary<(int, int), (Color, Color)>();
	private readonly Queue<byte[]> _paintChanges = new Queue<byte[]>();
	private float _nextPaintScan;

	private void ResetPaintSync()
	{
		_paint.Clear();
		_paintChanges.Clear();
	}

	private void SyncPaint()
	{
		if (_known == null) return;
		ApplyPaint();
		if (Time.unscaledTime < _nextPaintScan) return;
		_nextPaintScan = Time.unscaledTime + 0.5f;
		foreach (Device device in Controllers.worldController.devices)
		{
			if (device == null || device.guid < 0 || device.isLoading) continue;
			foreach (ComponentHandler component in device.allComponents)
			{
				(int, int) key = (device.guid, component.agentId.guid);
				(Color, Color) now = (component.colorizer.primaryColor, component.colorizer.secondaryColor);
				bool seen = _paint.TryGetValue(key, out (Color, Color) old);
				if (seen && old.Equals(now)) continue;
				_paint[key] = now;
				// first sighting: the colors already travelled with the device
				if (!seen) continue;
				byte[] data = new byte[PaintSize];
				data[0] = Version;
				data[1] = MsgPaint;
				Buffer.BlockCopy(new int[] { key.Item1, key.Item2 }, 0, data, 2, 8);
				Color a = now.Item1, b = now.Item2;
				Buffer.BlockCopy(new float[] { a.r, a.g, a.b, a.a, b.r, b.g, b.b, b.a }, 0, data, 10, 32);
				Publish(data);
			}
		}
	}

	private void ApplyPaint()
	{
		while (_paintChanges.Count > 0)
		{
			byte[] data = _paintChanges.Peek();
			int[] id = new int[2];
			Buffer.BlockCopy(data, 2, id, 0, 8);
			Device device = FindDevice(id[0]);
			// the device is being rebuilt: try again later
			if (device != null && device.isLoading) return;
			_paintChanges.Dequeue();
			if (device == null) continue;
			float[] v = new float[8];
			Buffer.BlockCopy(data, 10, v, 0, 32);
			foreach (ComponentHandler component in device.allComponents)
			{
				if (component.agentId.guid != id[1]) continue;
				component.PaintRGB(new Color(v[0], v[1], v[2], v[3]), secondary: false);
				component.PaintRGB(new Color(v[4], v[5], v[6], v[7]), secondary: true);
				// remember what was applied so it is not sent back
				_paint[(id[0], id[1])] = (component.colorizer.primaryColor, component.colorizer.secondaryColor);
			}
		}
	}
}
