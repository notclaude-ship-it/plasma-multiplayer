using System;
using System.Collections.Generic;
using System.IO;

namespace Community;

// Logic that needs neither Unity nor Steam, covered by tests/

// Reliable messages wait here while Steam's send buffer is full: dropping one desyncs the world for good
internal class Outbox
{
	private readonly Func<ulong, byte[], bool> _send; // false: buffer full, try again later
	private readonly Dictionary<ulong, Queue<byte[]>> _waiting = new Dictionary<ulong, Queue<byte[]>>();

	public Outbox(Func<ulong, byte[], bool> send) => _send = send;

	public bool IsEmpty(ulong id) => !_waiting.ContainsKey(id);

	public void Send(ulong id, byte[] data)
	{
		if (!_waiting.TryGetValue(id, out Queue<byte[]> queue))
		{
			if (_send(id, data)) return;
			_waiting[id] = queue = new Queue<byte[]>();
		}
		queue.Enqueue(data);
	}

	public void Flush(ICollection<ulong> members)
	{
		if (_waiting.Count == 0) return;
		foreach (ulong id in new List<ulong>(_waiting.Keys))
		{
			Queue<byte[]> queue = _waiting[id];
			if (!members.Contains(id)) queue.Clear();
			while (queue.Count > 0 && _send(id, queue.Peek())) queue.Dequeue();
			if (queue.Count == 0) _waiting.Remove(id);
		}
	}

	public void Clear() => _waiting.Clear();
}

// Messages too large for one packet, cut into consecutive parts and put back together
internal class Parts
{
	public const int Header = 10; // version, type, total, offset
	public const int MaxTotal = 16 * 1024 * 1024;

	private readonly Dictionary<ulong, (byte[] data, int received)> _partial = new Dictionary<ulong, (byte[], int)>();

	public static IEnumerable<byte[]> Split(byte version, byte type, byte[] message, int size)
	{
		for (int offset = 0; offset < message.Length; offset += size)
		{
			int length = Math.Min(size, message.Length - offset);
			byte[] part = new byte[Header + length];
			part[0] = version;
			part[1] = type;
			Buffer.BlockCopy(new int[] { message.Length, offset }, 0, part, 2, 8);
			Buffer.BlockCopy(message, offset, part, Header, length);
			yield return part;
		}
	}

	// the whole message once its last part is there, null before that
	public byte[] Add(ulong sender, byte[] part)
	{
		if (part.Length <= Header) return null;
		int total = BitConverter.ToInt32(part, 2), offset = BitConverter.ToInt32(part, 6), length = part.Length - Header;
		if (offset == 0 && total > 0 && total <= MaxTotal) _partial[sender] = (new byte[total], 0);
		if (!_partial.TryGetValue(sender, out var message) || total != message.data.Length || offset != message.received || length > total - offset)
		{
			_partial.Remove(sender);
			return null;
		}
		Buffer.BlockCopy(part, Header, message.data, offset, length);
		_partial[sender] = (message.data, offset + length);
		if (offset + length < total) return null;
		_partial.Remove(sender);
		return message.data;
	}

	public void Clear() => _partial.Clear();
}

internal static class Changes
{
	// only the latest version of a device matters: each one applied rebuilds it
	public static void Enqueue(Queue<byte[]> queue, byte[] data)
	{
		int guid = BitConverter.ToInt32(data, 2);
		for (int i = queue.Count; i > 0; i--)
		{
			byte[] older = queue.Dequeue();
			if (BitConverter.ToInt32(older, 2) != guid) queue.Enqueue(older);
		}
		queue.Enqueue(data);
	}

	// a small packet can unpack into gigabytes
	public static byte[] ReadAll(Stream stream, int limit)
	{
		MemoryStream result = new MemoryStream();
		byte[] buffer = new byte[81920];
		int read;
		while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
		{
			if (result.Length + read > limit) throw new InvalidDataException("device too large");
			result.Write(buffer, 0, read);
		}
		return result.ToArray();
	}
}

// Each guest numbers its devices in its own block, given by the host
internal class IdBlocks
{
	public const int Size = 1000000;

	private int _last; // a block is never given twice: undo can bring back an old number

	public void SkipTo(int block) => _last = Math.Max(_last, block);

	// 0 when nothing is left (never seen in practice: 2146 blocks)
	public int Next(IEnumerable<int> used)
	{
		HashSet<int> taken = new HashSet<int>();
		foreach (int guid in used) taken.Add(guid / Size);
		for (int block = _last + 1; block < int.MaxValue / Size; block++)
		{
			if (taken.Contains(block)) continue;
			_last = block;
			return block;
		}
		return 0;
	}
}

// Voice samples: waits for a little audio before playing, or every late packet is heard as a crackle
internal class VoiceBuffer
{
	private const float Ahead = 0.08f, MaxWait = 0.15f; // seconds

	private readonly Queue<float> _samples = new Queue<float>();
	private float _step = 1f, _position, _current;
	private int _ahead, _maxWait, _waited;
	private bool _playing;

	public void Add(byte[] pcm, int bytes, int rate, int output)
	{
		lock (_samples)
		{
			_step = (float)rate / output;
			_ahead = (int)(rate * Ahead);
			_maxWait = (int)(output * MaxWait);
			for (int i = 0; i + 1 < bytes; i += 2) _samples.Enqueue((short)(pcm[i] | pcm[i + 1] << 8) / 32768f);
			// drop the oldest audio rather than let the delay grow (about half a second)
			while (_samples.Count > rate / 2) _samples.Dequeue();
		}
	}

	public void Read(float[] data, int channels, float gain)
	{
		lock (_samples)
		{
			for (int i = 0; i < data.Length; i += channels)
			{
				float value = Math.Max(-1f, Math.Min(1f, Next() * gain));
				for (int c = 0; c < channels; c++) data[i + c] = value;
			}
		}
	}

	private float Next()
	{
		if (!_playing)
		{
			// the end of a sentence can be shorter than the wait: do not keep it for the next one
			if (_samples.Count == 0 || (_samples.Count < _ahead && ++_waited < _maxWait)) return 0f;
			_playing = true;
			_waited = 0;
		}
		_position += _step;
		while (_position >= 1f)
		{
			_position -= 1f;
			if (_samples.Count == 0)
			{
				_playing = false;
				_position = 0f;
				return _current = 0f;
			}
			_current = _samples.Dequeue();
		}
		return _current;
	}
}
