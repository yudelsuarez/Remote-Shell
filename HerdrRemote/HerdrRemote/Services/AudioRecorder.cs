using System.Buffers.Binary;
using System.Diagnostics;

namespace HerdrRemote.Services;

// Records microphone input for cloud dictation as Opus in an Ogg file (OggOpusWriter), compressed while it records, and
// reports the input level. Platform implementations in Platforms/<os>/AudioRecorder.<os>.cs use an iOS AVAudioEngine input
// tap or Android AudioRecord and hand over 16 kHz mono 16-bit PCM. At 24 kbit/s ten minutes is about 1.8 MB (19.2 MB as
// PCM); every supported cloud engine documents Ogg Opus as an accepted format.
// StartNative and StopNative run on the main thread; the native side calls Write from its own thread.
internal sealed partial class AudioRecorder : IDisposable
{
	internal const int SampleRate = 16000;
	internal const int Bitrate = 24000;
	private static readonly string Prefix = "dictation-";

	private readonly object _gate = new();
	private FileStream? _file;
	private OggOpusWriter? _ogg;
	private short[] _frames = [];
	private long _dataBytes;
	private long _levelAt;
	private double _sumSquares;
	private int _samples;
	private bool _stopped;

	public string Path { get; } = System.IO.Path.Combine(FileSystem.CacheDirectory, Prefix + Guid.NewGuid().ToString("N") + ".ogg");

	// Reports levels from 0 to 1 on the native thread, at most 10 times per second.
	public event Action<float>? Level;

	// Preserves recorded audio when the system takes the microphone for a call, Siri or another audio-focus change.
	public event Action? Interrupted;

	internal void RaiseInterrupted() => Interrupted?.Invoke();

	// Receives every block of samples on the native thread, before it is compressed; the span is valid only during the call.
	internal delegate void SamplesHandler(ReadOnlySpan<short> samples);
	public SamplesHandler? Samples;

	// Receives every compressed 20 ms packet on the native thread, before Samples gets the block that completed its frame.
	public OggOpusWriter.PacketHandler? Packets;

	// Seconds of audio recorded so far: 16-bit mono PCM is two bytes a sample.
	public double Seconds { get { lock (_gate) { return _dataBytes / (2.0 * SampleRate); } } }

	// Opens the file and microphone; returns false and releases both if the microphone cannot start.
	public bool Start()
	{
		try
		{
			_file = new FileStream(Path, FileMode.Create, FileAccess.Write, FileShare.Read);
			_ogg = new OggOpusWriter(_file, SampleRate, Bitrate) { Packet = Packets };
			if (StartNative()) { return true; }
		}
		catch (Exception ex) { Debug.WriteLine($"[Dictation] recorder start failed: {ex.GetType().Name}"); }
		Delete();
		return false;
	}

	// Stops recording and finalizes the Ogg file; returns false if no audio was recorded.
	public bool Stop()
	{
		StopNative();
		lock (_gate)
		{
			_stopped = true;
			if (_file is not { } file) { return false; }
			_file = null;
			OggOpusWriter? ogg = _ogg;
			_ogg = null;
			try { ogg?.Finish(); }
			catch (Exception ex)
			{
				Debug.WriteLine($"[Dictation] recorder finish failed: {ex.GetType().Name}");
				return false;
			}
			finally { file.Dispose(); }
			return _dataBytes > 0;
		}
	}

	public void Dispose()
	{
		Stop();
		Delete();
	}

	public void Delete()
	{
		lock (_gate) { _file?.Dispose(); _file = null; _ogg = null; }
		try { File.Delete(Path); }
		catch (Exception ex) { Debug.WriteLine($"[Dictation] recording delete failed: {ex.GetType().Name}"); }
	}

	// Accepts 16-bit little-endian mono PCM from the native thread.
	internal void Write(ReadOnlySpan<byte> pcm)
	{
		lock (_gate)
		{
			if (_stopped || _ogg is null) { return; }
			int frames = pcm.Length / 2;
			if (_frames.Length < frames) { _frames = new short[frames]; }
			for (int i = 0; i < frames; i++)
			{
				short sample = BinaryPrimitives.ReadInt16LittleEndian(pcm[(i * 2)..]);
				_frames[i] = sample;
				_sumSquares += AudioLevel.Square(sample);
				_samples++;
			}
			_ogg.Write(_frames.AsSpan(0, frames));
			Samples?.Invoke(_frames.AsSpan(0, frames));
			_dataBytes += frames * 2;
			long now = Environment.TickCount64;
			if (now - _levelAt < 100 || _samples == 0) { return; }
			_levelAt = now;
			float level = AudioLevel.FromRms(Math.Sqrt(_sumSquares / _samples));
			_sumSquares = 0;
			_samples = 0;
			Level?.Invoke(level);
		}
	}

	// Removes cached recordings left behind after a crash or process termination, in any format an earlier build wrote.
	internal static void DeleteStale()
	{
		try
		{
			foreach (string file in Directory.EnumerateFiles(FileSystem.CacheDirectory, Prefix + "*")) { File.Delete(file); }
		}
		catch (Exception ex) { Debug.WriteLine($"[Dictation] stale recordings: {ex.GetType().Name}"); }
	}

	private partial bool StartNative();
	private partial void StopNative();
}

// Speech is typically around -30 to -10 dBFS. Map RMS logarithmically from -60 dB (0) to -10 dB (1).
internal static class AudioLevel
{
	// Speech sits at or above this level and room noise below it.
	public const float Speech = 0.35f;

	// The square of a 16-bit sample taken as -1 to 1, for an RMS sum.
	public static double Square(short sample) => sample / 32768.0 * (sample / 32768.0);

	public static float FromRms(double rms)
	{
		if (rms <= 0.000_001) { return 0; }
		double db = 20 * Math.Log10(rms);
		return (float)Math.Clamp((db + 60) / 50, 0, 1);
	}
}
