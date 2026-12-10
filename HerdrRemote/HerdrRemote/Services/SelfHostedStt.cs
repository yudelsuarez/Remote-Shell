using System.Diagnostics;
using System.Threading.Channels;
using Languages;

namespace HerdrRemote.Services;

// Dictation with your own OpenAI-compatible server. While the microphone is on, the recording is cut into phrases at the
// speaker's pauses and each phrase is sent to the server. The phrase still being spoken is sent again as it grows, so its
// text is written while the speaker talks; a closed phrase's text is not changed again, except that words too short to be
// a phrase are sent together with the phrase before them. When the microphone stops only the words after the last pause
// are sent, and the text already shown is the dictation: the whole recording sent again would be slow and could change
// words that are right.
// The whole recording is sent only when a phrase did not arrive or none was cut; when that request fails the shown text
// is removed and the recording is kept for a retry.
// The address is its own setting and the key its own secret; they are not the reading voice's.
internal sealed class SelfHostedStt : ISpeechToText
{
	internal const string KeyId = "selfhosted.stt";
	// The longest piece sent; phrases are cut two seconds before it, which leaves room for the audio sent before them
	// or for a few last words sent together with the phrase.
	internal static readonly TimeSpan RouteLimit = TimeSpan.FromSeconds(20);
	internal static readonly TimeSpan PhraseLimit = TimeSpan.FromSeconds(18);
	// Shorter phrases come out wrong without their neighbours' context, so they wait for more words.
	internal static readonly TimeSpan PhraseMinimum = TimeSpan.FromSeconds(3);
	// They do not wait for ever: a few words followed by this much quiet are sent with the phrase before them,
	// so a word said alone still shows.
	private static readonly TimeSpan ShortWait = TimeSpan.FromMilliseconds(1500);
	// Quiet that ends a phrase. With it a 54 s sample recording is cut into nine phrases of 3.5 to 9.4 s; not
	// measured on other voices.
	private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(500);
	// New audio the open phrase needs before it is sent again, from its first speech: its first words show before it is
	// PhraseMinimum long, and are corrected by the next sends. The next one also waits for the previous answer, so a slow
	// server is not flooded and a fast one sets the pace.
	private static readonly TimeSpan Refresh = TimeSpan.FromMilliseconds(500);
	// How much of the text already written goes with each piece as context, after the speaker's own words. Measured on a
	// sample recording with 200: without it the first second of a phrase came out as English guesses ("Blocks", "Get the
	// info get in") although Spanish was asked; with it, as Spanish ("No", "que te enfoque en"), and quiet audio still
	// gave no text.
	private const int ContextLength = 200;
	// Alone, a phrase's first words come out wrong while it is short ("No commit" for "los commits"), so the end of the audio
	// before it goes with it and the words the server times in that audio are left out. Measured on nine phrases sent every
	// half second: 30 written words in a hundred changed without it, 12 with two seconds; four seconds were no better.
	private static readonly TimeSpan Before = TimeSpan.FromSeconds(2);
	// One compressed packet holds 20 ms of audio.
	private const int PacketsPerSecond = 50;
	// The longest piece took 3.6 s on an idle server; this allows for a busy one.
	private static readonly TimeSpan PieceTimeout = TimeSpan.FromSeconds(20);
	// Measured: ten minutes of audio take 74 to 78 s with the server idle.
	private static readonly TimeSpan FinalTimeout = TimeSpan.FromSeconds(60);
	private const double FinalTimeoutPerSecond = 0.25;

	public string Id => "selfhosted";
	public string Name => i18n.Translate("Your server");
	// The key is optional: it is sent only when saved.
	public bool NeedsKey => false;
	public bool Streams => false;

	internal static string BaseUrl => App.Setting("stt.selfhosted.base_url", "");
	internal static string Model => App.Setting("stt.selfhosted.model", "");

	public Task<string?> CheckAsync(string language, CancellationToken ct) => Task.FromResult(SelfHostedTts.CheckBaseUrl(BaseUrl) is null ? null : i18n.Translate("Set your dictation server's base URL in Settings first."));

	public IDictation Start(string language, IReadOnlyList<string> terms) => new Run(language, string.Join(", ", terms));

	private sealed class Run : IRetryable
	{
		// A closed phrase, or the phrase still being spoken (Open), as the recorder's compressed packets of 20 ms each.
		private readonly record struct Piece(byte[][] Packets, bool Open);
		// A piece's text and how many of its last characters were said in its last `Before` of audio: null when the server
		// gave no usable word times.
		private readonly record struct Heard(string Text, int? Repeated);

		private readonly string _language;
		private readonly string _prompt;
		private readonly string _baseUrl = BaseUrl;
		private readonly string _model = Model;
		private readonly AudioRecorder _recorder = new();
		private readonly PhraseCutter _cutter;
		private readonly Channel<Piece> _pieces = Channel.CreateUnbounded<Piece>(new UnboundedChannelOptions { SingleReader = true });
		private readonly TaskCompletionSource<SttFailureKind?> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private readonly CancellationTokenSource _cancel = new();
		// Ends the phrase requests alone: the whole-recording upload and its retry keep their own token.
		private readonly CancellationTokenSource _liveCancel = new();
		// Guards the shown text and the order of Partial and Committed: no Partial is raised after the dictation's text.
		private readonly object _gate = new();
		private readonly Task _live;
		// Text of the closed phrases, the same without the last one, and the open phrase's text so far.
		private string _closed = "";
		private string _earlier = "";
		private string _open = "";
		// The last closed phrase: words under PhraseMinimum are sent together with it.
		private byte[][]? _last;
		private readonly SettledWords _settled = new();
		// The end of the audio before the next phrase, and how many of the last characters of _closed were said in it: sent
		// as audio they are not sent as written context too, or the server leaves out words of the phrase. Both come from
		// the last closed phrase's answer; there is no earlier audio when it did not tell the characters.
		private byte[][] _before = [];
		private int _repeated;
		private volatile bool _liveOff;
		// A closed phrase has no text from the server: the whole recording is sent when the microphone stops.
		private volatile bool _missed;
		private int _openWaiting;
		// The request of the open phrase in flight: a phrase that closes cancels it, so its own text does not wait behind it.
		private readonly object _openGate = new();
		private CancellationTokenSource? _openCancel;
		private bool _cut;
		private bool _final;
		private bool _stopped;

		public Run(string language, string prompt)
		{
			_language = language;
			_prompt = prompt;
			_cutter = new PhraseCutter(AudioRecorder.SampleRate, PhraseMinimum, PhraseLimit, Pause, ShortWait, Refresh, phrase =>
			{
				_cut = true;
				if (!_pieces.Writer.TryWrite(new Piece(phrase, false))) { _missed = true; }
				// Off this thread: the request's continuation must not run on the recorder's.
				lock (_openGate) { _ = _openCancel?.CancelAsync(); }
			}, packets =>
			{
				if (_liveOff || Interlocked.CompareExchange(ref _openWaiting, 1, 0) != 0) { return false; }
				if (_pieces.Writer.TryWrite(new Piece(packets.ToArray(), true))) { return true; }
				_openWaiting = 0;
				return false;
			});
			_recorder.Level += level => Level?.Invoke(level);
			_recorder.Packets = _cutter.AddPacket;
			_recorder.Samples = _cutter.Add;
			_recorder.Interrupted += () => MainThread.BeginInvokeOnMainThread(() => _ = StopAsync());
			if (!_recorder.Start())
			{
				_stopped = true;
				_pieces.Writer.TryComplete();
				_live = Task.CompletedTask;
				_ended.TrySetResult(SttFailureKind.Audio);
				return;
			}
			_live = Task.Run(LiveAsync);
		}

		public event Action<string>? Partial;
		public event Action<string>? Committed;
		public event Action<float>? Level;

		public Task<SttFailureKind?> Ended => _ended.Task;

		public bool HasRecording => File.Exists(_recorder.Path);

		// Sends the pieces in the order they were spoken, one at a time. Ending before every closed phrase has its text (a
		// refused key, no such route, a cancel, an error) counts as a missed phrase.
		private async Task LiveAsync()
		{
			bool all = false;
			try
			{
				string? key = await KeyAsync().ConfigureAwait(false);
				await foreach (Piece piece in _pieces.Reader.ReadAllAsync(_liveCancel.Token).ConfigureAwait(false))
				{
					if (piece.Open)
					{
						string? soFar = null;
						using CancellationTokenSource open = CancellationTokenSource.CreateLinkedTokenSource(_liveCancel.Token);
						lock (_openGate) { _openCancel = open; }
						try
						{
							// Something newer is already waiting: this view of the open phrase is old.
							if (!_pieces.Reader.TryPeek(out _)) { soFar = (await SendAsync(key, _before, piece.Packets, _closed, _repeated, open.Token).ConfigureAwait(false))?.Text; }
						}
						catch (OperationCanceledException) when (!_liveCancel.IsCancellationRequested) { }
						finally
						{
							lock (_openGate) { _openCancel = null; }
						}
						_openWaiting = 0;
						if (_liveOff) { return; }
						if (soFar is not null) { Show(_closed, _settled.Take(soFar)); }
						continue;
					}
					_settled.Clear();
					// Shorter pieces come out wrong alone, so they go with the phrase before them when both fit.
					bool joined = _last is not null && piece.Packets.Length < PhraseMinimum.TotalSeconds * PacketsPerSecond && _last.Length + piece.Packets.Length <= RouteLimit.TotalSeconds * PacketsPerSecond;
					byte[][] packets = joined ? [.. _last!, .. piece.Packets] : piece.Packets;
					Heard? heard = joined ? await SendAsync(key, [], packets, _earlier, 0, _liveCancel.Token).ConfigureAwait(false) : await SendAsync(key, _before, packets, _closed, _repeated, _liveCancel.Token).ConfigureAwait(false);
					if (_liveOff) { return; }
					// No text for the last phrase and the words after it together: the phrase keeps the text it had, and the
					// audio before the next one stays the phrase's own.
					if (joined && heard is { Text.Length: 0 }) { continue; }
					_before = heard?.Repeated is null ? [] : packets[Math.Max(0, packets.Length - (int)(Before.TotalSeconds * PacketsPerSecond))..];
					_repeated = heard?.Repeated ?? 0;
					string? text = heard?.Text;
					if (text is null)
					{
						_missed = true;
						continue;
					}
					string before = joined ? _earlier : _closed;
					_earlier = before;
					_last = packets;
					Show(text.Length == 0 ? before : before.Length == 0 ? text : before + " " + text, "");
				}
				all = true;
			}
			catch (OperationCanceledException) { }
			catch (Exception ex) { Debug.WriteLine($"[Dictation] live {ex.GetType().Name}"); }
			finally
			{
				if (!all) { _missed = true; }
				_liveOff = true;
			}
		}

		// The piece's text, empty when it has no speech, or null when the server did not give one. `before` is the text written
		// before the piece and `earlier` the audio before it, whose last `repeated` characters of `before` it holds. A server
		// that refuses the key or has no such route gets no more pieces.
		private async Task<Heard?> SendAsync(string? key, byte[][] earlier, byte[][] packets, string before, int repeated, CancellationToken ct)
		{
			string written = earlier.Length == 0 ? before : before[..^Math.Min(repeated, before.Length)].TrimEnd();
			string context = written.Length > ContextLength ? written[^ContextLength..] : written;
			string prompt = context.Length == 0 ? _prompt : _prompt.Length == 0 ? context : _prompt + ". " + context;
			using MemoryStream audio = new();
			OggOpusWriter ogg = new(audio, AudioRecorder.SampleRate);
			foreach (byte[] packet in earlier) { ogg.WritePacket(packet); }
			foreach (byte[] packet in packets) { ogg.WritePacket(packet); }
			ogg.Finish();
			audio.Position = 0;
			TtsClient.ApiReply<TtsClient.Transcript> reply = await App.Tts.SelfHostedTranscribeAsync(_baseUrl, key, _model, _language, true, audio, prompt, PieceTimeout, ct).ConfigureAwait(false);
			if (reply.Status is 401 or 403 or 404 or 405) { _liveOff = true; }
			if (reply.Status is < 200 or > 299 || reply.Value is null) { return null; }
			string text = reply.Value.Text.Trim();
			// Nothing was heard: none of the written text is in this audio.
			if (text.Length == 0) { return new Heard("", 0); }
			// The word times are used only when the words put together are the text, as in 115 of 115 measured answers.
			// Without them the earlier audio's words cannot be left out, so the piece is sent again alone.
			if (reply.Value.Words is not { } timed || string.Concat(timed.Select(word => word.Text)).Trim() != text) { return earlier.Length == 0 ? new Heard(text, null) : await SendAsync(key, [], packets, before, 0, ct).ConfigureAwait(false); }
			// A word belongs to the audio its middle falls in.
			double from = (double)earlier.Length / PacketsPerSecond;
			double last = (double)(earlier.Length + packets.Length) / PacketsPerSecond - Before.TotalSeconds;
			TtsClient.HeardWord[] words = [.. timed.Where(word => (word.Start + word.End) / 2 >= from)];
			return new Heard(string.Concat(words.Select(word => word.Text)).Trim(), string.Concat(words.Where(word => (word.Start + word.End) / 2 >= last).Select(word => word.Text)).Trim().Length);
		}

		private void Show(string closed, string open)
		{
			lock (_gate)
			{
				if (_final || (closed == _closed && open == _open)) { return; }
				_closed = closed;
				_open = open;
				Partial?.Invoke(open.Length == 0 ? closed : closed.Length == 0 ? open : closed + " " + open);
			}
		}

		public async Task StopAsync()
		{
			if (_stopped) { return; }
			_stopped = true;
			bool recorded = _recorder.Stop();
			_cutter.Finish();
			_pieces.Writer.TryComplete();
			if (!recorded)
			{
				_liveCancel.Cancel();
				_recorder.Delete();
				_ended.TrySetResult(null);
				return;
			}
			await _live.ConfigureAwait(false);
			_ended.TrySetResult(_missed || !_cut ? await UploadAsync().ConfigureAwait(false) : End(null, _closed));
		}

		public Task<SttFailureKind?> RetryAsync() => UploadAsync();

		// The whole recording in one request. Its answer replaces the shown text, whatever it is: no speech leaves
		// nothing, and a failure keeps the recording for a retry.
		private async Task<SttFailureKind?> UploadAsync()
		{
			SttFailureKind? failure = null;
			string text = "";
			try
			{
				string? key = await KeyAsync().ConfigureAwait(false);
				TimeSpan timeout = FinalTimeout + TimeSpan.FromSeconds(_recorder.Seconds * FinalTimeoutPerSecond);
				await using FileStream audio = new(_recorder.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
				TtsClient.ApiReply<TtsClient.Transcript> reply = await App.Tts.SelfHostedTranscribeAsync(_baseUrl, key, _model, _language, false, audio, _prompt, timeout, _cancel.Token).ConfigureAwait(false);
				if (reply.Status is < 200 or > 299 || reply.Value is null) { failure = SttFailure.Classify(reply.Status, reply.Error); }
				else { text = reply.Value.Text.Trim(); }
			}
			catch (OperationCanceledException) { return null; }
			catch (IOException) { failure = SttFailureKind.Unknown; }
			catch (Exception ex)
			{
				Debug.WriteLine($"[Dictation] upload selfhosted: {ex.GetType().Name}");
				failure = SttFailureKind.Unknown;
			}
			return End(failure, text);
		}

		// Ends the shown text: the dictation's text takes its place, or nothing does when it failed, so a retry never writes
		// the same words twice.
		private SttFailureKind? End(SttFailureKind? failure, string text)
		{
			lock (_gate)
			{
				_final = true;
				if (_closed.Length > 0 || _open.Length > 0)
				{
					_closed = "";
					_open = "";
					Partial?.Invoke("");
				}
				if (failure is not null) { return failure; }
				_recorder.Delete();
				if (text.Length > 0) { Committed?.Invoke(text); }
				return null;
			}
		}

		private static async Task<string?> KeyAsync()
		{
			try { return await App.GetApiKeyAsync(KeyId).ConfigureAwait(false); }
			catch (Exception ex)
			{
				Debug.WriteLine($"[Dictation] key read selfhosted: {ex.GetType().Name}");
				return null;
			}
		}

		public void Cancel()
		{
			_stopped = true;
			_cancel.Cancel();
			_liveCancel.Cancel();
			_pieces.Writer.TryComplete();
			_recorder.Dispose();
			_ended.TrySetResult(null);
		}

		public void Discard() => _recorder.Delete();
	}
}
