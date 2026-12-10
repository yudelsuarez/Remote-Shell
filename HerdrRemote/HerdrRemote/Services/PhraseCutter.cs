namespace HerdrRemote.Services;

// Cuts a stream of mono samples into phrases at the speaker's pauses. A phrase is handed over when it has speech, is at least
// `minimum` long and is followed by `pause` of quiet; one that reaches `limit` without a pause is cut at its quietest point
// of the last three seconds; a shorter one is handed over as it is after `wait` of quiet. Quiet before the first speech is
// dropped except for a short lead-in. An open phrase is offered to `open` after each `refresh` of new audio until taken.
// Pieces are the recorder's own packets (AddPacket, each before the samples of its frame), never compressed again.
// AddPacket and Add run on the recorder's thread; Finish runs after the recorder has stopped.
internal sealed class PhraseCutter
{
	private const float Speech = AudioLevel.Speech;
	// Levels are taken over 20 ms frames, the length of one packet.
	private const int FramesPerSecond = 50;
	// Quiet kept before a phrase's first speech, so its first sound is not clipped.
	private static readonly TimeSpan Lead = TimeSpan.FromMilliseconds(200);
	// How far back a phrase at its limit looks for its quietest point.
	private static readonly TimeSpan Search = TimeSpan.FromSeconds(3);
	private readonly int _minimum, _limit, _pause, _lead, _search, _refresh, _wait;
	private readonly short[] _samples;
	private readonly float[] _levels;
	private readonly byte[][] _packets;
	private readonly Queue<byte[]> _compressed = new();
	private readonly Action<byte[][]> _phrase;
	private readonly OpenHandler _open;
	private readonly object _gate = new();
	private int _count;
	private int _fill;
	private int _quiet;
	private int _unseen;
	private bool _speech;

	// The open phrase's packets so far, valid only during the call; false when it was not taken.
	internal delegate bool OpenHandler(ReadOnlySpan<byte[]> packets);

	public PhraseCutter(int sampleRate, TimeSpan minimum, TimeSpan limit, TimeSpan pause, TimeSpan wait, TimeSpan refresh, Action<byte[][]> phrase, OpenHandler open)
	{
		_minimum = Frames(minimum);
		_limit = Frames(limit);
		_pause = Frames(pause);
		_lead = Frames(Lead);
		_search = Frames(Search);
		_refresh = Frames(refresh);
		_wait = Frames(wait);
		_samples = new short[sampleRate / FramesPerSecond];
		_levels = new float[_limit + 1];
		_packets = new byte[_limit + 1][];
		_phrase = phrase;
		_open = open;
		int Frames(TimeSpan time) => (int)(time.TotalSeconds * FramesPerSecond);
	}

	public void AddPacket(ReadOnlySpan<byte> packet)
	{
		lock (_gate) { _compressed.Enqueue(packet.ToArray()); }
	}

	public void Add(ReadOnlySpan<short> samples)
	{
		lock (_gate)
		{
			while (samples.Length > 0)
			{
				int take = Math.Min(_samples.Length - _fill, samples.Length);
				samples[..take].CopyTo(_samples.AsSpan(_fill));
				_fill += take;
				samples = samples[take..];
				if (_fill == _samples.Length)
				{
					_fill = 0;
					Frame();
				}
			}
		}
	}

	private void Frame()
	{
		double sum = 0;
		foreach (short sample in _samples) { sum += AudioLevel.Square(sample); }
		float level = AudioLevel.FromRms(Math.Sqrt(sum / _samples.Length));
		_levels[_count] = level;
		_packets[_count] = _compressed.TryDequeue(out byte[]? packet) ? packet : [];
		_count++;
		if (level >= Speech)
		{
			_speech = true;
			_quiet = 0;
		}
		else { _quiet++; }
		if (!_speech)
		{
			if (_count > _lead) { Drop(_count - _lead); }
			return;
		}
		if (_quiet >= (_count - _quiet >= _minimum ? _pause : _wait))
		{
			Cut(_count - _quiet + _lead);
			return;
		}
		if (_count < _limit)
		{
			_unseen++;
			if (_unseen >= _refresh && _open(_packets.AsSpan(0, _count))) { _unseen = 0; }
			return;
		}
		int at = _count - _search;
		for (int i = at; i < _count; i++)
		{
			if (_levels[i] <= _levels[at]) { at = i; }
		}
		Cut(Math.Max(at, 1));
	}

	// Hands over the first `frames` frames and keeps the rest as the start of the next phrase.
	private void Cut(int frames)
	{
		frames = Math.Min(frames, _count);
		_phrase(_packets[..frames]);
		Drop(frames);
		_speech = false;
		_quiet = 0;
		_unseen = 0;
		for (int i = 0; i < _count; i++)
		{
			if (_levels[i] >= Speech) { _speech = true; _quiet = 0; }
			else { _quiet++; }
		}
	}

	private void Drop(int frames)
	{
		int kept = _count - frames;
		_packets.AsSpan(frames, kept).CopyTo(_packets);
		_levels.AsSpan(frames, kept).CopyTo(_levels);
		_count = kept;
	}

	// The words after the last pause, whatever their length.
	public void Finish()
	{
		lock (_gate)
		{
			if (_speech) { _phrase(_packets[.._count]); }
			_compressed.Clear();
			_count = 0;
			_fill = 0;
			_speech = false;
			_quiet = 0;
			_unseen = 0;
		}
	}
}
