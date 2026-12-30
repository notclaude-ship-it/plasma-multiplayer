using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Community;

int failed = 0;
void Check(string name, bool ok)
{
	Console.WriteLine((ok ? "ok    " : "FAIL  ") + name);
	if (!ok) failed++;
}
byte[] Message(int guid, byte type, byte tag) => new byte[] { 18, type }.Concat(BitConverter.GetBytes(guid)).Append(tag).ToArray();

// outbox: order kept through a full buffer, one slow guest does not hold up the others
{
	List<(ulong, byte)> sent = new();
	HashSet<ulong> full = new() { 1 };
	Outbox box = new((id, d) => { if (full.Contains(id)) return false; sent.Add((id, d[0])); return true; });
	for (byte i = 0; i < 3; i++) { box.Send(1, new[] { i }); box.Send(2, new[] { i }); }
	Check("outbox: other guest not blocked", sent.SequenceEqual(new (ulong, byte)[] { (2, 0), (2, 1), (2, 2) }));
	sent.Clear();
	full.Clear();
	box.Send(1, new byte[] { 3 });
	Check("outbox: a new message does not overtake", sent.Count == 0 && !box.IsEmpty(1));
	box.Flush(new HashSet<ulong> { 1, 2 });
	Check("outbox: order kept", sent.Select(s => s.Item2).SequenceEqual(new byte[] { 0, 1, 2, 3 }) && box.IsEmpty(1));
	full.Add(1);
	box.Send(1, new byte[] { 9 });
	full.Clear();
	sent.Clear();
	box.Flush(new HashSet<ulong> { 2 });
	Check("outbox: purged when the guest leaves", sent.Count == 0 && box.IsEmpty(1));
}

// parts
{
	byte[] big = new byte[300001];
	new Random(1).NextBytes(big);
	List<byte[]> parts = Parts.Split(18, 14, big, 131072).ToList();
	Parts box = new();
	byte[] other = null, whole = null;
	List<byte[]> small = Parts.Split(18, 14, new byte[] { 1, 2, 3 }, 2).ToList();
	box.Add(2, small[0]);
	foreach (byte[] p in parts) { Check("parts: nothing before the end", whole == null); whole = box.Add(1, p); }
	other = box.Add(2, small[1]);
	Check("parts: rebuilt", parts.Count == 3 && whole != null && whole.SequenceEqual(big));
	Check("parts: senders kept apart", other != null && other.SequenceEqual(new byte[] { 1, 2, 3 }));
	box.Add(1, parts[0]);
	Check("parts: missing part refused", box.Add(1, parts[2]) == null && box.Add(1, parts[1]) == null);
	byte[] huge = (byte[])parts[0].Clone();
	BitConverter.GetBytes(int.MaxValue).CopyTo(huge, 2);
	Check("parts: absurd size refused", box.Add(1, huge) == null);
	byte[] negative = (byte[])parts[1].Clone();
	BitConverter.GetBytes(-5).CopyTo(negative, 6);
	box.Add(1, parts[0]);
	Check("parts: negative offset refused", box.Add(1, negative) == null);
}

// coalescing
{
	Queue<byte[]> q = new();
	Changes.Enqueue(q, Message(7, 3, 1));
	Changes.Enqueue(q, Message(8, 3, 2));
	Changes.Enqueue(q, Message(7, 3, 3));
	Changes.Enqueue(q, Message(9, 3, 4));
	Changes.Enqueue(q, Message(8, 4, 5));
	Check("changes: last version of each device", q.Select(d => d[6]).SequenceEqual(new byte[] { 3, 4, 5 }));
	bool refused = false;
	try { Changes.ReadAll(new MemoryStream(new byte[1000]), 999); } catch (InvalidDataException) { refused = true; }
	Check("changes: unpacking limit", refused && Changes.ReadAll(new MemoryStream(new byte[1000]), 1000).Length == 1000);
}

// number blocks
{
	IdBlocks blocks = new();
	int[] used = { 3, 12, 1000004, 3000000 };
	int a = blocks.Next(used), b = blocks.Next(used), c = blocks.Next(used);
	Check("blocks: free and distinct", a == 2 && b == 4 && c == 5);
	blocks.SkipTo(68);
	Check("blocks: skip", blocks.Next(used) == 69);
	blocks.SkipTo(5000);
	Check("blocks: exhausted", blocks.Next(used) == 0);
	Check("blocks: no overflow", (long)(int.MaxValue / IdBlocks.Size - 1) * IdBlocks.Size + IdBlocks.Size - 1 <= int.MaxValue);
}

// voice
{
	byte[] Tone(int samples) => Enumerable.Range(0, samples).SelectMany(_ => BitConverter.GetBytes((short)16384)).ToArray();
	int Heard(float[] data) => data.Count(v => v > 0.4f);
	VoiceBuffer voice = new();
	float[] block = new float[1000];
	voice.Add(Tone(2000), 4000, 48000, 48000);
	voice.Read(block, 1, 1f);
	Check("voice: waits for 80 ms", Heard(block) == 0);
	voice.Add(Tone(2000), 4000, 48000, 48000);
	voice.Read(block, 1, 1f);
	Check("voice: then plays without a hole", Heard(block) == 1000);
	float[] rest = new float[4000];
	voice.Read(rest, 1, 1f);
	Check("voice: plays to the end", Heard(rest) == 3000);
	voice.Add(Tone(500), 1000, 48000, 48000);
	float[] tail = new float[8000];
	voice.Read(tail, 1, 1f);
	Check("voice: a short tail is not kept", Heard(tail) == 500);
	VoiceBuffer stereo = new();
	stereo.Add(Tone(4800), 9600, 24000, 48000);
	float[] two = new float[40000];
	stereo.Read(two, 2, 4f);
	Check("voice: resampled, stereo, clipped", Math.Abs(two.Count(v => v == 1f) - 9600 * 2) <= 4);
}

Console.WriteLine(failed == 0 ? "all passed" : failed + " failed");
return failed;
