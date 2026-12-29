using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Steamworks;
using UnityEngine;

namespace Community;

// Push-to-talk voice chat: Steam records and compresses, Unity plays
public partial class Multiplayer
{
	private const int VoiceChannel = 13;
	private const int MaxVoiceBytes = 8192;
	// proximity voice: full volume up to the first distance, silent from the second (meters)
	private const float VoiceNear = 5f;
	private const float VoiceFar = 40f;

	private bool _talking;
	private float _lastSent = -1f;
	private readonly byte[] _voiceOut = new byte[MaxVoiceBytes + 1];
	private readonly byte[] _voiceIn = new byte[MaxVoiceBytes];
	private readonly byte[] _pcm = new byte[96000];
	private readonly Dictionary<ulong, VoiceOutput> _voices = new Dictionary<ulong, VoiceOutput>();

	private void UpdateVoice()
	{
		bool wanted = VoiceConfig.Enabled.Value && (!VoiceConfig.PushToTalk.Value
			|| Application.isFocused && !_typing && !_window && Input.GetKey(VoiceConfig.TalkKey.Value));
		if (wanted != _talking) SetTalking(wanted);
		SendVoice();
		ReceiveVoice();
		foreach (ulong id in new List<ulong>(_voices.Keys))
		{
			if (!_members.Contains(id)) RemoveVoice(id);
			else if (_voices[id] != null) _voices[id].gain = VoiceGain(id);
		}
	}

	private void SetTalking(bool talking)
	{
		_talking = talking;
		if (talking) SteamUser.StartVoiceRecording();
		else SteamUser.StopVoiceRecording();
		SteamFriends.SetInGameVoiceSpeaking(SteamUser.GetSteamID(), talking);
	}

	// drained every frame: Steam still has a little audio after the key is released
	private void SendVoice()
	{
		if (SteamUser.GetAvailableVoice(out uint available) != EVoiceResult.k_EVoiceResultOK || available == 0) return;
		byte[] buffer = new byte[MaxVoiceBytes];
		if (SteamUser.GetVoice(true, buffer, MaxVoiceBytes, out uint written) != EVoiceResult.k_EVoiceResultOK || written == 0) return;
		_voiceOut[0] = Version;
		Buffer.BlockCopy(buffer, 0, _voiceOut, 1, (int)written);
		GCHandle handle = GCHandle.Alloc(_voiceOut, GCHandleType.Pinned);
		foreach (ulong id in _members)
		{
			SteamNetworkingIdentity target = default(SteamNetworkingIdentity);
			target.SetSteamID64(id);
			// 1 = unreliable, sent at once
			SteamNetworkingMessages.SendMessageToUser(ref target, handle.AddrOfPinnedObject(), written + 1, 1, VoiceChannel);
		}
		handle.Free();
		_lastSent = Time.unscaledTime;
	}

	private void ReceiveVoice()
	{
		int count = SteamNetworkingMessages.ReceiveMessagesOnChannel(VoiceChannel, _inbox, _inbox.Length);
		for (int i = 0; i < count; i++)
		{
			SteamNetworkingMessage_t message = Marshal.PtrToStructure<SteamNetworkingMessage_t>(_inbox[i]);
			ulong sender = message.m_identityPeer.GetSteamID64();
			int size = message.m_cbSize - 1;
			if (VoiceConfig.Enabled.Value && size > 0 && size <= MaxVoiceBytes && _members.Contains(sender) && Marshal.ReadByte(message.m_pData) == Version)
			{
				Marshal.Copy(IntPtr.Add(message.m_pData, 1), _voiceIn, 0, size);
				PlayVoice(sender, size);
			}
			SteamNetworkingMessage_t.Release(_inbox[i]);
		}
	}

	private void PlayVoice(ulong id, int size)
	{
		int output = AudioSettings.outputSampleRate;
		if (output <= 0) return;
		uint rate = (uint)Mathf.Clamp(output, 11025, 48000);
		if (SteamUser.DecompressVoice(_voiceIn, (uint)size, _pcm, (uint)_pcm.Length, out uint written, rate) != EVoiceResult.k_EVoiceResultOK) return;
		if (!_voices.TryGetValue(id, out VoiceOutput voice) || voice == null)
		{
			GameObject speaker = new GameObject("RemoteVoice");
			DontDestroyOnLoad(speaker);
			AudioSource source = speaker.AddComponent<AudioSource>();
			source.spatialBlend = 0f;
			source.ignoreListenerPause = true;
			voice = speaker.AddComponent<VoiceOutput>();
			source.Play();
			_voices[id] = voice;
			Debug.Log("[MP] voice received, output rate " + output);
		}
		voice.gain = VoiceGain(id);
		voice.Add(_pcm, (int)written, (float)rate / output);
	}

	// a player whose position is unknown (loading) stays at normal volume
	private float VoiceGain(ulong id)
	{
		float volume = VoiceConfig.Volume.Value / 100f;
		RigidbodyCharacter local = LocalCharacter();
		if (!Proximity || local == null || !_remotes.TryGetValue(id, out Remote remote)) return volume;
		float distance = Vector3.Distance(local.position, remote.target);
		return volume * Mathf.InverseLerp(VoiceFar, VoiceNear, distance);
	}

	private void DrawVoice(float height)
	{
		if (!_lobby.IsValid()) return;
		float y = 10f;
		if (_talking && Time.unscaledTime - _lastSent < 0.3f) { GUI.Label(new Rect(12f, y, 400f, 22f), "[mic] " + SteamFriends.GetPersonaName()); y += 20f; }
		foreach (KeyValuePair<ulong, VoiceOutput> pair in _voices)
		{
			if (pair.Value == null || Time.unscaledTime - pair.Value.lastHeard > 0.3f || Proximity && pair.Value.gain <= 0f) continue;
			GUI.Label(new Rect(12f, y, 400f, 22f), "[speaking] " + SteamFriends.GetFriendPersonaName(new CSteamID(pair.Key)));
			y += 20f;
		}
	}

	private void RemoveVoice(ulong id)
	{
		if (_voices.TryGetValue(id, out VoiceOutput voice) && voice != null) Destroy(voice.gameObject);
		_voices.Remove(id);
	}

	private void StopVoice()
	{
		if (_talking) SetTalking(false);
		foreach (ulong id in new List<ulong>(_voices.Keys)) RemoveVoice(id);
	}
}

// queue of samples read by the audio thread
public class VoiceOutput : MonoBehaviour
{
	public float lastHeard;
	public float gain = 1f;
	private readonly Queue<float> _samples = new Queue<float>();
	private float _step = 1f;
	private float _position;
	private float _current;

	public void Add(byte[] pcm, int bytes, float step)
	{
		lastHeard = Time.unscaledTime;
		lock (_samples)
		{
			_step = step;
			for (int i = 0; i + 1 < bytes; i += 2) _samples.Enqueue((short)(pcm[i] | pcm[i + 1] << 8) / 32768f);
			// drop the oldest audio rather than let the delay grow (about half a second)
			while (_samples.Count > 24000) _samples.Dequeue();
		}
	}

	private void OnAudioFilterRead(float[] data, int channels)
	{
		lock (_samples)
		{
			for (int i = 0; i < data.Length; i += channels)
			{
				_position += _step;
				while (_position >= 1f)
				{
					_position -= 1f;
					_current = _samples.Count > 0 ? _samples.Dequeue() : 0f;
				}
				for (int c = 0; c < channels; c++) data[i + c] = Mathf.Clamp(_current * gain, -1f, 1f);
			}
		}
	}
}
