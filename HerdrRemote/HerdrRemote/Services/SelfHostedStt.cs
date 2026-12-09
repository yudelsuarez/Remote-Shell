using System.Diagnostics;
using System.Threading.Channels;
using Languages;

namespace HerdrRemote.Services;

// Dictation with your own OpenAI-compatible server. While the microphone is on, the recording is cut into phrases at the
// speaker's pauses and each phrase is sent to the server's provisional route. The phrase still being spoken is sent again
// every second and a half, so its text grows while the speaker talks; a closed phrase's text is not changed again, except
// that words too short to be a phrase are sent together with the phrase before them. When the microphone stops only the
// words after the last pause are sent, and the text already shown is the dictation: the whole recording sent again
// would be slow and could change words that are right.
// The whole recording goes to the normal route only when a phrase did not arrive or none was cut, which is also how a
// server without the provisional route (404 or 405) works; when that request fails the shown text is
// removed and the recording is kept for a retry.
// The address is its own setting and the key its own secret; they are not the reading voice's.
internal sealed class SelfHostedStt : ISpeechToText
{
	internal const string KeyId = "selfhosted.stt";
	// The provisional route refuses audio over 20 s; phrases are cut two seconds before that, which leaves room for the
	// lead-in and for a few last words sent together with the phrase.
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
	// How often the open phrase is sent, from its first speech: its first words show before it is PhraseMinimum long, and
	// are corrected by the next sends. The next one waits for the previous answer, so a slow server is not flooded.
	private static readonly TimeSpan Refresh = TimeSpan.FromMilliseconds(1500);
	// How much of the text already written goes with each piece as context, after the speaker's own words. Measured on a
	// sample recording with 200: without it the first second of a phrase came out as English guesses ("Blocks", "Get the
	// info get in") although Spanish was asked; with it, as Spanish ("No", "que te enfoque en"), and quiet audio still
	// gave no text.
	private const int ContextLength = 200;
	// The longest piece took 3.6 s on an idle server; this allows for a busy one.
	private static readonly TimeSpan ProvisionalTimeout = TimeSpan.FromSeconds(20);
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
		// A closed phrase, or the phrase still being spoken (Open).
		private readonly record struct Piece(short[] Samples, bool Open);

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
		private short[]? _last;
		private volatile bool _liveOff;
		// A closed phrase has no text from the server: the whole recording is sent when the microphone stops.
		private volatile bool _missed;
		private int _openWaiting;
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
			}, samples =>
			{
				if (!_liveOff && Interlocked.CompareExchange(ref _openWaiting, 1, 0) == 0)
				{
					if (!_pieces.Writer.TryWrite(new Piece(samples.ToArray(), true))) { _openWaiting = 0; }
				}
			});
			_recorder.Level += level => Level?.Invoke(level);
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
		// refused key, no provisional route, a cancel, an error) counts as a missed phrase.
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
						// Something newer is already waiting: this view of the open phrase is old.
						bool old = _pieces.Reader.TryPeek(out _);
						string? soFar = old ? null : await SendAsync(key, piece.Samples, _closed).ConfigureAwait(false);
						_openWaiting = 0;
						if (_liveOff) { return; }
						if (soFar is not null) { Show(_closed, soFar); }
						continue;
					}
					// Shorter pieces come out wrong alone, so they go with the phrase before them when both fit.
					bool joined = _last is not null && piece.Samples.Length < PhraseMinimum.TotalSeconds * AudioRecorder.SampleRate && _last.Length + piece.Samples.Length <= RouteLimit.TotalSeconds * AudioRecorder.SampleRate;
					short[] samples = joined ? [.. _last!, .. piece.Samples] : piece.Samples;
					string? text = await SendAsync(key, samples, joined ? _earlier : _closed).ConfigureAwait(false);
					if (_liveOff) { return; }
					if (text is null)
					{
						_missed = true;
						continue;
					}
					// No text for the last phrase and the words after it together: the phrase keeps the text it had.
					if (joined && text.Length == 0) { continue; }
					string before = joined ? _earlier : _closed;
					_earlier = before;
					_last = samples;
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
		// before the piece. A server that refuses the key or has no provisional route gets no more pieces.
		private async Task<string?> SendAsync(string? key, short[] samples, string before)
		{
			string context = before.Length > ContextLength ? before[^ContextLength..] : before;
			string prompt = context.Length == 0 ? _prompt : _prompt.Length == 0 ? context : _prompt + ". " + context;
			using MemoryStream audio = new();
			OggOpusWriter ogg = new(audio, AudioRecorder.SampleRate, AudioRecorder.Bitrate);
			ogg.Write(samples);
			ogg.Finish();
			audio.Position = 0;
			TtsClient.ApiReply<string> reply = await App.Tts.SelfHostedTranscribeAsync(_baseUrl, key, "", _language, true, audio, prompt, ProvisionalTimeout, _liveCancel.Token).ConfigureAwait(false);
			if (reply.Status is 401 or 403 or 404 or 405) { _liveOff = true; }
			return reply.Status is < 200 or > 299 ? null : reply.Value?.Trim();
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

		// The whole recording to the normal route. Its answer replaces the shown text, whatever it is: no speech leaves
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
				TtsClient.ApiReply<string> reply = await App.Tts.SelfHostedTranscribeAsync(_baseUrl, key, _model, _language, false, audio, _prompt, timeout, _cancel.Token).ConfigureAwait(false);
				if (reply.Status is < 200 or > 299 || reply.Value is null) { failure = SttFailure.Classify(reply.Status, reply.Error); }
				else { text = reply.Value.Trim(); }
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
