using Godot;

/// The demo's music: an AudioStreamPlayer3DRTA playing a loop it makes itself (bass, plucked notes, sharp taps), so the
/// demo needs no sound files. The bass comes through the door, the taps show the room's echo.
public partial class RCGIDemoSpeaker : AudioStreamPlayer3DRTA
{
	private const int Rate = 44100;
	private const float Beat = 0.4f;
	private const int Beats = 8;
	private const int Wrap = 64;

	public override void _Ready()
	{
		Stream = MakeLoop();
		base._Ready();
		Play();
	}

	private static AudioStreamWav MakeLoop()
	{
		int length = (int)(Rate * Beat * Beats);
		var mix = new float[length];
		var rng = new RandomNumberGenerator { Seed = 3 };
		float[] notes = [220f, 261.6f, 329.6f, 392f, 440f, 392f, 329.6f, 261.6f];
		for (int b = 0; b < Beats; b++)
		{
			float bass = b < Beats / 2 ? 55f : 65.4f;
			bool tap = b % 2 == 1;
			for (int i = 0; i < Rate * Beat * 2; i++)
			{
				float t = i / (float)Rate;
				float start = Mathf.Min(1f, t * 400f);
				float v = 0.35f * start * Mathf.Exp(-t * 4f) * (Mathf.Sin(Mathf.Tau * bass * t) + 0.4f * Mathf.Sin(Mathf.Tau * bass * 2f * t));
				for (int h = 1; h <= 6; h++)
					v += 0.16f / h * start * Mathf.Exp(-t * (4f + h * 3f)) * Mathf.Sin(Mathf.Tau * notes[b] * h * t);
				if (tap)
					v += 0.5f * Mathf.Exp(-t * 90f) * rng.RandfRange(-1f, 1f);
				mix[(int)(b * Beat * Rate + i) % length] += v;
			}
		}
		// The loop's start once more past its end: the engine reads a little past the end as it wraps (a pop otherwise).
		var wav = Wav(length + Wrap, i => mix[i % length]);
		wav.LoopMode = AudioStreamWav.LoopModeEnum.Forward;
		wav.LoopEnd = length;
		return wav;
	}

	/// A short clap (a burst of noise), for RCGIDemoScene.
	public static AudioStreamWav MakeClap()
	{
		var rng = new RandomNumberGenerator { Seed = 7 };
		return Wav((int)(Rate * 0.15f), i =>
		{
			float t = i / (float)Rate;
			return 0.9f * Mathf.Min(1f, t * 2000f) * Mathf.Exp(-t * 40f) * rng.RandfRange(-1f, 1f);
		});
	}

	private static AudioStreamWav Wav(int length, System.Func<int, float> sample)
	{
		var data = new byte[length * 2];
		for (int i = 0; i < length; i++)
		{
			short s = (short)(Mathf.Clamp(sample(i), -1f, 1f) * 32000f);
			data[i * 2] = (byte)s;
			data[i * 2 + 1] = (byte)(s >> 8);
		}
		return new AudioStreamWav { Data = data, Format = AudioStreamWav.FormatEnum.Format16Bits, MixRate = Rate };
	}
}
