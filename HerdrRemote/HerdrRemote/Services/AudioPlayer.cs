using System.Diagnostics;

namespace HerdrRemote.Services;

// Streams signed 16-bit little-endian mono PCM at SampleRate through Android AudioTrack or iOS AVAudioEngine.
// Only one playback runs at a time; starting another stops the previous one. Platform implementations are in
// Platforms/<os>/AudioPlayer.<os>.cs. PlayAsync, Open, Write, End, StopNative, Pause, Resume, BeginRead and EndRead run on the main thread.
public static partial class AudioPlayer
{
	internal const int SampleRate = 24000;
	internal const int ChunkBytes = 8000;
	internal const int QueueBytes = SampleRate * 2 * 2;
	// Digital silence: samples of 0 or ±1 (measured at a voice's sentence edges). A real pause inside speech keeps a low signal
	// (measured: 94% of its samples above it), so only digital silence is ever trimmed.
	private const int Silent = 1;

	// The byte offset of the first (fromStart) or last 16-bit sample above Silent in data[from..to), or -1 when there is none.
	private static int Sound(byte[] data, int from, int to, bool fromStart)
	{
		int step = fromStart ? 2 : -2;
		for (int i = fromStart ? from : to - 2; i >= from && i < to; i += step)
		{
			if (Math.Abs((int)(short)(data[i] | data[i + 1] << 8)) > Silent) { return i; }
		}
		return -1;
	}

	private static float _rate = 1;
	public static bool SetRate(float rate)
	{
		if (rate is not (0.8f or 1f or 1.25f or 1.5f) || !ApplyRate(rate)) { return false; }
		_rate = rate;
		return true;
	}
	private static partial bool ApplyRate(float rate);

	// Plays incoming chunks and invokes playing on the first sound. Completes after playback drains, or throws
	// OperationCanceledException when ct cancels. Cleanup waits for this playback to end before rethrowing a source failure.
	// A source that sends no audio throws InvalidOperationException.
	// Digital silence at a sentence's edges is trimmed for every provider, as it piles up between sentences; the voice's own quiet
	// tail stays as the pause.
	internal static async Task PlayAsync(IAsyncEnumerable<byte[]> pcm, Action playing, CancellationToken ct)
	{
		ct.ThrowIfCancellationRequested();
		TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
		Playback playback = Open(done);
		using CancellationTokenSource capacity = CancellationTokenSource.CreateLinkedTokenSource(ct, playback.Stopped.Token);
		using CancellationTokenRegistration stop = ct.Register(() => MainThread.BeginInvokeOnMainThread(() => StopNative(playback)));
		bool any = false;
		void Started()
		{
			if (!any)
			{
				any = true;
				playing();
			}
		}
		async Task PlayRange(byte[] data, int from, int to)
		{
			for (int offset = from; offset < to; offset += ChunkBytes)
			{
				await playback.Slots.WaitAsync(capacity.Token);
				ct.ThrowIfCancellationRequested();
				Write(playback, data[offset..Math.Min(offset + ChunkBytes, to)]);
			}
		}
		try
		{
			// Silent: the whole digital silence since the last sound, kept as the pieces it came in (each copied once, never rejoined).
			// It plays only when sound follows, so a pause inside the sentence plays whole and the silence after the last sound is dropped.
			List<byte[]> silent = [];
			// The last byte of a piece that split a sample; it starts the next piece.
			byte[] odd = [];
			bool received = false;
			await foreach (byte[] piece in pcm.WithCancellation(ct))
			{
				received |= piece.Length > 0;
				byte[] data = odd.Length == 0 ? piece : [.. odd, .. piece];
				int whole = data.Length & ~1;
				odd = data[whole..];
				int first = any ? 0 : Sound(data, 0, whole, true);
				// Silence before the first sound is dropped.
				if (first < 0) { continue; }
				int last = Sound(data, first, whole, false);
				if (last < 0)
				{
					silent.Add(data[first..whole]);
					continue;
				}
				Started();
				foreach (byte[] run in silent) { await PlayRange(run, 0, run.Length); }
				silent.Clear();
				await PlayRange(data, first, last + 2);
				if (last + 2 < whole) { silent.Add(data[(last + 2)..whole]); }
			}

			// A sentence that is only silence still counts as played, so the reading goes on.
			if (received) { Started(); }
		}
		catch
		{
			StopNative(playback);
			try { await done.Task; }
			catch (Exception ex) when (ct.IsCancellationRequested) { Debug.WriteLine($"[AudioPlayer] stopped playback failed: {ex.GetType().Name}"); }
			throw;
		}
		End(playback);
		await done.Task;
		if (!any) { throw new InvalidOperationException("The reply had no audio."); }
	}

	public static partial void Pause();
	public static partial void Resume();

	// A session's chunks share one native player; a replacement waits for the previous session to release it.
	private static int _reads;

	private static bool Reading => _reads > 0;

	internal static void BeginRead() => _reads++;

	internal static void EndRead()
	{
		if (_reads == 0) { return; }
		_reads--;
		if (_reads == 0) { ReadEnded(); }
	}

	// Releases the shared player while a read waits for more text, just as at the end of a read.
	// The next playback reopens it, so waiting retains no audio resources.
	internal static void Idle()
	{
		if (Reading) { ReadEnded(); }
	}

	// Releases the player after the last read: releases Android's track, or stops and resets the iOS engine.
	private static partial void ReadEnded();

	// Prepares the reading audio session; iOS playback works even with the silent switch on.
	internal static partial void PrepareSession();

	// Native state for one playback. Write, End and StopNative affect only this playback and do nothing after it ends.
	private sealed partial class Playback
	{
		public readonly SemaphoreSlim Slots = new(QueueBytes / ChunkBytes, QueueBytes / ChunkBytes);
		public readonly CancellationTokenSource Stopped = new();
	}
	private static void ReleaseSlot(Playback playback)
	{
		if (!playback.Stopped.IsCancellationRequested) { playback.Slots.Release(); }
	}

	private static partial Playback Open(TaskCompletionSource done);
	private static partial void Write(Playback playback, byte[] pcm);
	// Completes done after all queued audio has played.
	private static partial void End(Playback playback);
	// Discards queued audio and completes done immediately.
	private static partial void StopNative(Playback playback);
}
