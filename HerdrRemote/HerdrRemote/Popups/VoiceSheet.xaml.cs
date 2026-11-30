using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Diagnostics;
using HerdrRemote;
using HerdrRemote.Pages;
using HerdrRemote.Services;
using Languages;

namespace Popups;

// Draft, in-use and audition state have separate identities; only Use writes preferences.
// Three views share one sheet: Voices (the only one with a text field), Provider and Language (drawn Back, no field).
public partial class VoiceSheet : ContentView
{
	// Joins the parts of a sub-line or a summary.
	private const string Dot = " · ";

	internal sealed class VoiceRow(ChoiceOption option) : INotifyPropertyChanged
	{
		private string? _rest;
		public ChoiceOption Option { get; } = option;
		public string Name => Option.Text;
		public bool IsMarked { get; private set; }
		public bool IsInUse { get; init; }
		// What the field holds on a provider that takes typed IDs, offered as a voice.
		public bool IsTypedId { get; init; }
		// Not a catalog row: the saved or drafted voice the loaded catalog lacks. The count leaves it out.
		public bool IsExtra { get; init; }
		public bool NotListed { get; init; }
		public bool IsPreviewing { get; private set; }
		public string Phase { get; private set; } = "";
		// The accent part of the sub-line, then the rest in the quiet colour.
		public string Lead => IsPreviewing ? i18n.Translate(Phase == "waiting" ? "Generating sample…" : "Playing sample") : IsTypedId ? i18n.Translate("Use as voice ID") : IsInUse ? i18n.Translate("In use") : "";
		public string Rest
		{
			get
			{
				if (IsPreviewing || IsTypedId) { return ""; }
				_rest ??= string.Join(Dot, Details());
				return _rest.Length > 0 && Lead.Length > 0 ? Dot + _rest : _rest;
			}
		}
		public bool HasDetail => Lead.Length > 0 || Rest.Length > 0;
		public string StateDescription => string.Join(Dot, new[] { Lead, IsMarked ? i18n.Translate("Marked") : "" }.Where(text => text.Length > 0));
		public string ListenDescription => string.Format(i18n.Translate("Listen to {0}"), Name);
		public string ListenGlyph => IsPreviewing ? "\uE92E" : "\uE950";
		public string ActionDescription => IsPreviewing ? i18n.Translate("Stop sample") : ListenDescription;
		public event PropertyChangedEventHandler? PropertyChanged;

		// "Not in this list", the reported language, then the provider's detail unless it repeats the name or the language.
		private IEnumerable<string> Details()
		{
			if (NotListed) { yield return i18n.Translate("Not in this list"); }
			string? language = TtsProviders.ReportedLanguage(Option.Language);
			if (language is not null) { yield return language; }
			if (Option.Detail is { Length: > 0 } detail && !detail.Equals(Name, StringComparison.OrdinalIgnoreCase) && !detail.Equals(language, StringComparison.OrdinalIgnoreCase)) { yield return detail; }
		}

		public void Marked(bool value)
		{
			if (IsMarked == value) { return; }
			IsMarked = value;
			PropertyChanged?.Invoke(this, new(nameof(IsMarked)));
			PropertyChanged?.Invoke(this, new(nameof(StateDescription)));
		}
		public void Preview(string phase)
		{
			if (Phase == phase) { return; }
			Phase = phase;
			IsPreviewing = phase.Length > 0;
			foreach (string name in new[] { nameof(Phase), nameof(IsPreviewing), nameof(ListenGlyph), nameof(ActionDescription), nameof(Lead), nameof(Rest), nameof(HasDetail), nameof(StateDescription) })
			{ PropertyChanged?.Invoke(this, new(name)); }
		}
	}

	private enum SheetView { Voices, Providers, Languages }
	private enum ListState { Loading, Missing, Failed, Ready }

	private sealed record SetupDraft(ITtsProvider Provider, ChoiceOption? Voice, string? Manual, bool Own);

	private readonly Action<SetupDraft?> _close;
	private readonly bool _canSetUp;
	private readonly ReadingSession _session = App.Reading;
	private readonly ObservableCollection<VoiceRow> _visible = [];
	private readonly List<VoiceRow> _rows = [];
	private List<string> _languages = [];
	private ITtsProvider _provider;
	private SetupDraft? _returnDraft;
	private ChoiceList? _voices;
	private VoiceRow? _marked, _preview, _reveal, _typedRow;
	private CancellationTokenSource? _catalog, _sample;
	private Window? _window;
	private BottomSheet? _host;
	private int _load, _listen, _catalogCount;
	private long? _previewGeneration;
	private bool _closed, _committed, _own, _typed;
	private bool _compact;
	private bool _searching;
	private SheetView _view = SheetView.Voices;
	private ListState _state = ListState.Loading;
	private TtsAccess _access = TtsAccess.NotNeeded;
	private string? _notice;
	private string _sampleLanguage;
#if IOS
	private bool _searchKeyboard;
	private IDisposable? _keyboardShowing, _keyboardHidden;
#endif
	private readonly VerticalStackLayout _overflow = new();
	private readonly Thickness _headPadding, _searchMargin, _listBarMargin;
	private string _language = "";

	private VoiceSheet(Action<SetupDraft?> close, ITtsProvider? provider, SetupDraft? draft)
	{
		_close = close;
		_canSetUp = provider is null;
		_provider = provider ?? draft?.Provider ?? TtsProviders.Current;
		_returnDraft = draft;
		_own = draft?.Own ?? false;
		InitializeComponent();
		_headPadding = SheetHead.Padding;
		_searchMargin = SearchRow.Margin;
		_listBarMargin = ListBar.Margin;
#if ANDROID
		En_Search.HandlerChanged += (_, _) =>
		{
			if (En_Search.Handler?.PlatformView is Android.Widget.EditText edit)
			{
				edit.ViewAttachedToWindow += (_, _) => edit.ImeOptions |=
					(Android.Views.InputMethods.ImeAction)Android.Views.InputMethods.ImeFlags.NoExtractUi;
			}
		};
#endif
		Reading.CanInteract = () => !_closed && Parent is not null && _host is { IsClosing: false, Parent: not null };
		Reading.BeforeOpenSource = async page =>
		{
			Done_Clicked(this, EventArgs.Empty);
			await PopupsHandle.CloseAllAsync(page);
		};
		ParentChanged += (_, _) =>
		{
			if (_host is not null) { return; }
			Element? host = Parent;
			while (host is not null and not BottomSheet) { host = host.Parent; }
			if (host is not BottomSheet sheet) { return; }
			_host = sheet;
			sheet.Closing += Host_Closing;
			if (sheet.IsClosing) { CloseWork(); }
		};
		Items.ItemsSource = _visible;
		Items.Footer = null;
		Items.SizeChanged += (_, _) => RevealSavedVoice();
		Btn_Done.Text = i18n.Translate("Close");
		Lbl_Title.Text = i18n.Translate("Voice");
		Btn_Use.Text = i18n.Translate("Use this voice");
		Btn_More.Text = Btn_NoteMore.Text = i18n.Translate("Load more");
		Btn_BlockSecondary.Text = i18n.Translate("Set up");
		Lbl_Partial.Text = i18n.Translate("Showing part of the catalog");
		Lbl_NoteLine.Text = i18n.Translate("No matching voices.");
		Lbl_NoteMore.Text = i18n.Translate("Searched the loaded voices only.");
		Lbl_Provider.Text = i18n.Translate("Provider");
		Lbl_Access.Text = i18n.Translate("Access");
		Lbl_Voices.Text = i18n.Translate("Voices");
		Lbl_SampleWord.Text = i18n.Translate("Sample");
		Lbl_Public.Text = i18n.Translate("Public");
		Lbl_Own.Text = i18n.Translate("Yours");
		SemanticProperties.SetDescription(Btn_Back, i18n.Translate("Back"));
		SemanticProperties.SetDescription(Btn_KeyboardDown, i18n.Translate("Hide keyboard"));
		SemanticProperties.SetDescription(Btn_Refresh, i18n.Translate("Refresh"));
		SemanticProperties.SetDescription(En_Search, i18n.Translate("Search voices"));
		SemanticProperties.SetDescription(Btn_Clear, i18n.Translate("Clear search"));
		SemanticProperties.SetDescription(LanguageChip, i18n.Translate("Filter by language"));
		SemanticProperties.SetDescription(SampleSeg, i18n.Translate("Sample language"));
		SemanticProperties.SetDescription(Btn_Notice, i18n.Translate("Close"));
		_sampleLanguage = i18n.defaultLanguageCode.StartsWith("es", StringComparison.OrdinalIgnoreCase) ? "es" : "en";
		ShowSample();
		ShowScope();
		ShowLanguage();
		ApplyZones();
		Loaded += Sheet_Loaded;
		Unloaded += Sheet_Unloaded;
	}

	internal static async Task ShowAsync(ITtsProvider? provider = null)
	{
		if (App.CurrentShell is not AppShell shell
			|| shell.CurrentPage is not ContentPage { Content: Layout layout, Window: { } window } origin) { return; }
		bool AtOrigin() => ReferenceEquals(App.CurrentShell, shell) && ReferenceEquals(shell.CurrentPage, origin)
			&& ReferenceEquals(origin.Window, window) && ReferenceEquals(origin.Content, layout);

		SetupDraft? draft = null;
		while (AtOrigin())
		{
			// The result arrives only after the previous sheet is off the page.
			draft = await PopupsHandle.PopBottomSheetAsync<SetupDraft>(close => new VoiceSheet(close, provider, draft),
				CanInsert: (page, root) => ReferenceEquals(page, origin) && ReferenceEquals(root, layout) && AtOrigin());
			if (draft is null || !AtOrigin() || !await OpenSetupAsync(draft.Provider)) { return; }
		}

		async Task<bool> OpenSetupAsync(ITtsProvider selected)
		{
			TaskCompletionSource<bool> returned = new(TaskCreationOptions.RunContinuationsAsynchronously);
			Page? setup = null;
			void Navigated(object? sender, ShellNavigatedEventArgs e)
			{
				if (setup is null) { setup = shell.CurrentPage as Provider; }
				else if (!ReferenceEquals(shell.CurrentPage, setup)) { returned.TrySetResult(AtOrigin()); }
			}
			void Destroying(object? sender, EventArgs e) => returned.TrySetResult(false);
			window.Destroying += Destroying;
			try
			{
				await shell.NavigateAsync(async () =>
				{
					shell.Navigated += Navigated;
					await shell.GoToAsync("Provider", new ShellNavigationQueryParameters { ["provider"] = selected.Id });
					setup ??= shell.CurrentPage as Provider;
				}, canStart: AtOrigin);
				return setup is not null && await returned.Task;
			}
			catch (OperationCanceledException) { return false; }
			finally
			{
				shell.Navigated -= Navigated;
				window.Destroying -= Destroying;
			}
		}
	}

	internal static string Summary()
	{
		ITtsProvider provider = TtsProviders.Current;
		string voice = provider.VoiceSummary();
		int cut = voice.IndexOf(Dot, StringComparison.Ordinal);
		if (cut >= 0) { voice = voice[..cut]; }
		cut = voice.IndexOf(" - ", StringComparison.Ordinal);
		if (cut >= 0) { voice = voice[..cut]; }
		return provider.Name + Dot + voice;
	}

	private async void Sheet_Loaded(object? sender, EventArgs e)
	{
		if (_closed) { return; }
		Reading.Attach();
		_window = Window;
		if (_window is { } window) { window.Stopped += Window_Stopped; }
		_session.Changed += Session_Changed;
#if IOS
		_keyboardShowing = UIKit.UIKeyboard.Notifications.ObserveWillShow((_, _) =>
		{
			if (_searching) { _searchKeyboard = true; }
		});
		_keyboardHidden = UIKit.UIKeyboard.Notifications.ObserveDidHide((_, _) =>
		{
			if (!_searchKeyboard) { return; }
			_searchKeyboard = false;
			Dispatcher.Dispatch(() =>
			{
				if (_closed || En_Search.IsFocused || !_searching) { return; }
				SetSearching(false);
				((IView)Body).InvalidateMeasure();
				if (_host is { } host)
				{
					((IView)host).InvalidateMeasure();
					host.Refit(_compact ? true : null);
				}
			});
		});
#endif
		await LoadVoicesAsync();
	}

	private void Host_Closing(object? sender, EventArgs e) => CloseWork();

	private void CloseWork()
	{
		if (_closed) { return; }
		_closed = true;
		_load++;
		_catalog?.Cancel();
		StopSample();
		Reading.Detach();
	}

	// The destination is already active when a chooser lowers the keyboard and waits for its room back.
	// Do not trust IsFocused alone: moving the field between containers can clear it on Android while the keyboard
	// stays up, so the window's keyboard is always hidden.
	private async Task LowerKeyboardAsync()
	{
		if (_closed) { return; }
		bool up = En_Search.IsFocused || _searching;
		En_Search.Unfocus();
		Task hiding = PopupsHandle.HideKeyboardAsync();
		if (_host is { } host && (up || host.KeyboardShown)) { await host.WaitForRoomAsync(hiding); }
		else { await hiding; }
	}

	private void Sheet_Unloaded(object? sender, EventArgs e)
	{
		CloseWork();
		Reading.Detach();
#if IOS
		_keyboardShowing?.Dispose();
		_keyboardHidden?.Dispose();
		_keyboardShowing = _keyboardHidden = null;
#endif
		if (_host is { } host) { host.Closing -= Host_Closing; }
		_session.Changed -= Session_Changed;
		if (_window is { } window) { window.Stopped -= Window_Stopped; }
		_window = null;
	}

	private void Window_Stopped(object? sender, EventArgs e) => StopSample();

	private void Sheet_SizeChanged(object? sender, EventArgs e)
	{
		if (_closed || Height <= 0) { return; }
		UpdateCompactLayout();
	}

	// Short screens keep the field with Close on one line and Use in the footer; the reading bar, the card and the
	// list bar become the list's header, in the same order, and scroll with the rows.
	private void UpdateCompactLayout()
	{
		double limit = _host?.BodyHeightLimit ?? double.PositiveInfinity;
		if (Width <= 0 || limit <= 0 || !double.IsFinite(limit)) { return; }
		double HeightOf(View view) => view.IsVisible ? view.Measure(Width, double.PositiveInfinity).Height : 0;
		// Make room for at least one result before nonessential content can take its space.
		double wanted = Btn_Done.MinimumHeightRequest + _headPadding.VerticalThickness + (Reading.IsVisible ? HeightOf(ReadingSlot) : 0) + HeightOf(ProviderCard) + HeightOf(SearchRow) + (_compact && SearchRow.IsVisible ? _searchMargin.VerticalThickness : 0) + (ListBar.IsVisible ? ListBar.HeightRequest + _listBarMargin.VerticalThickness : 0) + 58 + (Btn_Use.IsVisible ? Btn_Use.HeightRequest + Btn_Use.Margin.VerticalThickness : 0);
		bool compact = wanted > limit;
#if IOS
		// Search temporarily hides rows. Don't promote a short sheet until those rows are restored.
		if (_searching && _compact) { return; }
#endif
		if (compact == _compact) { return; }
		_compact = compact;
		SheetHead.Padding = compact ? new Thickness(0, 0, _headPadding.Right, 0) : _headPadding;
		SearchRow.Margin = compact ? new Thickness(_searchMargin.Left, 0, _searchMargin.Right, 0) : _searchMargin;
		ListBar.Margin = compact ? new Thickness(14, 0, 8, 0) : _listBarMargin;
		Grid.SetRow(SheetHead, compact ? 3 : 0);
		Grid.SetColumn(SheetHead, compact ? 1 : 0);
		Grid.SetColumnSpan(SheetHead, compact ? 1 : 2);
		Grid.SetColumnSpan(SearchRow, compact ? 1 : 2);
		View[] moved = [ReadingSlot, ProviderCard, ListBar];
		if (compact)
		{
			foreach (View view in moved) { Body.Children.Remove(view); _overflow.Add(view); }
			Items.Header = _overflow;
		}
		else
		{
			Items.Header = null;
			_overflow.Children.Clear();
			foreach (View view in moved) { Body.Add(view); }
		}
		ApplyZones();
		_host?.Refit(compact || _searching);
	}

	// Every zone's visibility follows from the view, the list state, the search layout and the short-screen layout.
	private void ApplyZones()
	{
		bool voices = _view == SheetView.Voices;
		Btn_Back.IsVisible = !voices;
		Btn_KeyboardDown.IsVisible = voices && _searching;
		// While searching the reading bar and the card give their room to the list; Use stays above the keyboard.
		ReadingSlot.IsVisible = voices && !_searching;
		ProviderCard.IsVisible = voices && _canSetUp && !_searching;
		AccessRow.IsVisible = _access != TtsAccess.NotNeeded;
		SearchRow.IsVisible = voices && _state == ListState.Ready && (_typed || _voices?.Partial == true || _catalogCount > 8 || !string.IsNullOrEmpty(En_Search.Text));
		LanguageChip.IsVisible = _languages.Count > 0;
		ListBar.IsVisible = voices && _state != ListState.Missing;
		bool scope = _provider == TtsProviders.Fish && _state != ListState.Failed;
		ScopeSeg.IsVisible = scope;
		Lbl_Voices.IsVisible = !scope && _state != ListState.Failed;
		Btn_Refresh.IsVisible = _state != ListState.Failed;
		Items.IsVisible = voices && (_visible.Count > 0 || Items.Footer is not null || _compact);
		Choices.IsVisible = !voices;
		StateArea.IsVisible = voices && (ListNote.IsVisible || StateBlock.IsVisible);
		NoticeStrip.IsVisible = voices && _notice is not null;
		Btn_Use.IsVisible = voices && _state != ListState.Missing;
		Lbl_Title.IsVisible = !_compact || !voices || !SearchRow.IsVisible;
	}

	private void ShowView(SheetView view)
	{
		_view = view;
		ShowNotice(null);
		Lbl_Title.Text = i18n.Translate(view switch { SheetView.Providers => "Provider", SheetView.Languages => "Language", _ => "Voice" });
		ShowMarked();
		ApplyZones();
		_host?.Refit(_compact || _searching);
	}

	private void RevealSavedVoice()
	{
		if (_closed || _reveal is not { } row || Items.Width <= 0 || Items.Height <= 0) { return; }
		_reveal = null;
		if (_visible.Contains(row)) { Items.ScrollTo(row, position: ScrollToPosition.Center, animate: false); }
	}

	private static (string Text, string Style) AccessValue(ITtsProvider provider, TtsAccess access) => access switch
	{
		TtsAccess.NotNeeded => (i18n.Translate("No key needed"), "Lst.Value"),
		TtsAccess.Ready when provider == TtsProviders.SelfHosted => (Uri.TryCreate(SelfHostedTts.BaseUrl, UriKind.Absolute, out Uri? uri) ? uri.Authority : SelfHostedTts.BaseUrl, "Lst.ValueMono"),
		TtsAccess.Ready => (i18n.Translate("Key saved"), "Lst.Value"),
		TtsAccess.Missing => (i18n.Translate(provider == TtsProviders.SelfHosted ? "Not set up" : "No key saved"), "Lst.ValueNeed"),
		_ => (i18n.Translate("Key status unavailable"), "Lst.Value"),
	};

	private void ShowSample() => Segment(Cell_En, Lbl_En, Cell_Es, Lbl_Es, _sampleLanguage == "es");

	private void ShowScope() => Segment(Cell_Public, Lbl_Public, Cell_Own, Lbl_Own, _own);

	// A two-cell segment: the second cell is on when `second`, the first otherwise.
	private static void Segment(Border first, Label firstText, Border secondCell, Label secondText, bool second)
	{
		first.Style = App.Res<Style>(second ? "Seg.Cell" : "Seg.CellOn");
		secondCell.Style = App.Res<Style>(second ? "Seg.CellOn" : "Seg.Cell");
		firstText.Style = App.Res<Style>(second ? "Seg.Text" : "Seg.TextOn");
		secondText.Style = App.Res<Style>(second ? "Seg.TextOn" : "Seg.Text");
	}

	private void ShowLanguage()
	{
		Lbl_Language.Text = _language.Length == 0 ? i18n.Translate("All") : _language;
		// Accent while a language is set, the value colour otherwise.
		bool set = _language.Length > 0;
		Color light = App.Res<Color>(set ? "Acc" : "Ink2"), dark = App.Res<Color>(set ? "AccDark" : "Ink2Dark");
		Lbl_Language.SetAppThemeColor(Label.TextColorProperty, light, dark);
		Lbl_LanguageGlyph.SetAppThemeColor(Label.TextColorProperty, light, dark);
	}

	// One block in the list's place, or nothing, from the list state: an empty ready list has its own block.
	private void ShowBlock(string? error = null)
	{
		bool loading = _state == ListState.Loading;
		bool empty = _state == ListState.Ready && _catalogCount == 0;
		Spinner.IsVisible = Spinner.IsRunning = loading;
		Lbl_BlockGlyph.IsVisible = _state == ListState.Missing;
		Lbl_BlockTitle.Text = _state switch
		{
			ListState.Loading => i18n.Translate("Loading"),
			ListState.Missing => _provider == TtsProviders.SelfHosted ? i18n.Translate("Your server needs its base URL") : string.Format(i18n.Translate("{0} needs an API key"), _provider.Name),
			ListState.Failed => i18n.Translate("The voice list did not load"),
			_ when empty => i18n.Translate(_typed ? "This server does not list its voices" : "No voices found."),
			_ => "",
		};
		Lbl_BlockText.Text = _state switch
		{
			ListState.Missing when _provider != TtsProviders.SelfHosted => i18n.Translate("Save your key to load this provider's voices and listen to samples."),
			ListState.Failed => error ?? "",
			_ when empty && _typed => i18n.Translate("Type the voice ID in the field above. Listen checks it before you use it."),
			_ => "",
		};
		Lbl_BlockText.IsVisible = Lbl_BlockText.Text.Length > 0;
		Btn_BlockPrimary.Text = _state switch
		{
			ListState.Missing => i18n.Translate("Set up"),
			ListState.Failed => i18n.Translate("Try again"),
			_ when empty && !_typed => i18n.Translate("Refresh"),
			_ => "",
		};
		Btn_BlockPrimary.IsVisible = Btn_BlockPrimary.Text.Length > 0 && (_state != ListState.Missing || _canSetUp);
		Btn_BlockSecondary.IsVisible = _state == ListState.Failed && _canSetUp && _access != TtsAccess.NotNeeded;
		BlockButtons.IsVisible = Btn_BlockPrimary.IsVisible || Btn_BlockSecondary.IsVisible;
		StateBlock.HeightRequest = loading ? 3 * 58 : -1;
		StateBlock.IsVisible = loading || empty || _state is ListState.Missing or ListState.Failed;
	}

	// Listen failures, Check errors and refresh errors over a cached list. Cleared by the next action.
	private void ShowNotice(string? text)
	{
		if (_notice == text) { return; }
		_notice = text;
		Lbl_Notice.Text = text ?? "";
		ApplyZones();
	}

	private void ClearVoices()
	{
		_marked?.Marked(false);
		_marked = null;
		_reveal = null;
		_typedRow = null;
		_rows.Clear();
		_visible.Clear();
		_catalogCount = 0;
		_typed = false;
		_languages = [];
		_language = "";
		Items.Footer = null;
		ShowLanguage();
	}

	private async Task LoadVoicesAsync(bool refresh = false, bool more = false)
	{
		if (_closed) { return; }
		int load = ++_load;
		_catalog?.Cancel();
		using CancellationTokenSource request = new();
		_catalog = request;
		ITtsProvider provider = _provider;
		Btn_Refresh.IsEnabled = Btn_More.IsEnabled = Btn_NoteMore.IsEnabled = Btn_BlockPrimary.IsEnabled = false;
		Lbl_ProviderName.Text = provider.Name;
		Lbl_Mark.Text = TtsProviders.Glyph(provider.Id);
		try
		{
			if (!more)
			{
				// Decided before any network call.
				TtsAccess access = await TtsProviders.AccessAsync(provider);
				if (_closed || load != _load) { return; }
				_access = access;
				(string accessText, string accessStyle) = AccessValue(provider, access);
				Lbl_AccessValue.Text = accessText;
				Lbl_AccessValue.Style = App.Res<Style>(accessStyle);
				if (access == TtsAccess.Missing)
				{
					_state = ListState.Missing;
					_voices = null;
					ClearVoices();
					ShowBlock();
					ProjectRows();
					ShowMarked();
					return;
				}
				if (_catalogCount == 0)
				{
					_state = ListState.Loading;
					ShowBlock();
					ProjectRows();
				}
			}
			ChoiceList list = await TtsProviders.OptionsAsync(provider, "voice", request.Token, refresh: refresh,
				continuation: more ? _voices?.Continuation : null, own: _own);
			if (_closed || load != _load) { return; }
			if (list.Error is not null)
			{
				if (more) { ShowNotice(list.Error); return; }
				_voices = list;
				ShowFailed(provider, SavedId(provider, list), list.Error);
				return;
			}
			_voices = list;
			_typed = list.Field is not null;
			SetupDraft? draft = more ? null : _returnDraft;
			if (!more) { _returnDraft = null; }
			string? typedDraft = _typed ? draft?.Manual?.Trim() : null;
			string? markedId = _marked?.Option.Id ?? draft?.Voice?.Id ?? list.SelectedId;
			ChoiceOption? keep = _marked is { IsTypedId: false } marked ? marked.Option : draft?.Voice;

			// Rows are reused by identity so a refresh moves, inserts and removes rows instead of replacing them all.
			Dictionary<string, VoiceRow> old = [];
			foreach (VoiceRow row in _rows) { if (!row.IsExtra) { old.TryAdd(row.Option.Id, row); } }
			List<VoiceRow> rows = more ? [.. _rows] : [];
			HashSet<string> ids = more ? [.. old.Keys] : [];
			foreach (ChoiceOption option in list.Options)
			{
				if (!ids.Add(option.Id)) { continue; }
				bool inUse = provider == TtsProviders.Current && option.Id == list.SelectedId;
				rows.Add(old.TryGetValue(option.Id, out VoiceRow? same) && same.Option == option && same.IsInUse == inUse ? same : new(option) { IsInUse = inUse });
			}
			// A later page brought the real row of an extra one.
			rows.RemoveAll(row => row.IsExtra && ids.Contains(row.Option.Id));
			_catalogCount = ids.Count;
			if (list.SelectedId is { Length: > 0 } savedId && !ids.Contains(savedId) && !rows.Any(row => row.IsExtra && row.Option.Id == savedId))
			{
				rows.Insert(0, SavedRow(provider, savedId, notListed: !list.Partial && ids.Count > 0));
			}
			if (keep is not null && keep.Id.Length > 0 && keep.Id != list.SelectedId && !ids.Contains(keep.Id) && keep.Id != typedDraft && !rows.Any(row => row.Option.Id == keep.Id))
			{
				rows.Insert(rows.Count > 0 && rows[0].IsExtra ? 1 : 0, new(keep) { IsExtra = true });
			}
			_rows.Clear();
			_rows.AddRange(rows);
			if (_marked is { IsTypedId: false } stale && !_rows.Contains(stale)) { stale.Marked(false); _marked = null; }

			_languages = _rows.SelectMany(row => (row.Option.Languages ?? []).Prepend(row.Option.Language ?? ""))
				.Where(value => TtsProviders.ReportedLanguage(value) is not null).Distinct().Order().ToList();
			if (!_languages.Contains(_language)) { _language = ""; }
			ShowLanguage();
			En_Search.Placeholder = _typed ? (ids.Count == 0 ? list.Hint : null) ?? i18n.Translate("Search or type a voice ID") : i18n.Translate(_languages.Count > 0 ? "Search by name or language" : "Search by name");
			ShowScope();
			View? end = list.Partial ? EndRow : null;
			if (!ReferenceEquals(Items.Footer, end)) { Items.Footer = end; }
			Btn_More.IsVisible = list.Continuation is not null;
			if (!more)
			{
				string? language = App.Setting($"tts.{provider.Id}.lang", "auto");
				if (language == "auto") { language = _rows.FirstOrDefault(row => row.Option.Id == markedId)?.Option.Language; }
				if (language?.StartsWith("es", StringComparison.OrdinalIgnoreCase) == true) { _sampleLanguage = "es"; }
				else if (language?.StartsWith("en", StringComparison.OrdinalIgnoreCase) == true) { _sampleLanguage = "en"; }
				ShowSample();
			}
			_state = ListState.Ready;
			ShowBlock();
			// The draft's typed text comes back to the one field; it is never pre-filled with the saved ID.
			if (typedDraft is { Length: > 0 } && draft?.Manual is { } manual) { En_Search.Text = manual; }
			ProjectRows();
			if (_marked is null && markedId is not null && (_rows.FirstOrDefault(row => row.Option.Id == markedId) ?? (_typedRow?.Option.Id == markedId ? _typedRow : null)) is { } toMark)
			{
				Mark(toMark);
			}
			if (list.RefreshError is { } refreshError) { ShowNotice(list.Note is { } note ? $"{note} · {refreshError}" : refreshError); }
			ShowMarked();
			ApplyZones();
			if (!more && !refresh && draft is null && _marked is { } saved && saved.Option.Id == list.SelectedId)
			{
				_reveal = saved;
				Dispatcher.Dispatch(RevealSavedVoice);
			}
		}
		catch (OperationCanceledException) { }
		catch (Exception ex)
		{
			Debug.WriteLine($"[VoiceSheet] catalog: {ex.GetType().Name}");
			if (!_closed && load == _load)
			{
				string message = TtsFailure.Message(TtsFailureKind.Unknown, true);
				if (more || _catalogCount > 0) { ShowNotice(message); }
				else { ShowFailed(provider, SavedId(provider, _voices), message); }
			}
		}
		finally
		{
			if (_catalog == request)
			{
				_catalog = null;
				if (!_closed) { Btn_Refresh.IsEnabled = Btn_More.IsEnabled = Btn_NoteMore.IsEnabled = Btn_BlockPrimary.IsEnabled = true; }
			}
			if (!_closed && load == _load)
			{
				UpdateCompactLayout();
				_host?.Refit(_compact || _searching);
			}
		}
	}

	// An error list may not carry the saved voice: the provider's own setting tells it then.
	private static string SavedId(ITtsProvider provider, ChoiceList? list) => list?.SelectedId ?? App.Setting($"tts.{provider.Id}.voice", "");

	// The saved voice's row when the loaded catalog lacks it.
	private static VoiceRow SavedRow(ITtsProvider provider, string id, bool notListed = false) => new(new(id, App.Setting($"tts.{provider.Id}.voice_name", id))) { IsExtra = true, IsInUse = provider == TtsProviders.Current, NotListed = notListed };

	// The voice list did not load: the saved voice keeps its row (Listen and Use still work on it), the error is in the list.
	private void ShowFailed(ITtsProvider provider, string? savedId, string error)
	{
		_state = ListState.Failed;
		VoiceRow? saved = savedId is { Length: > 0 } ? _rows.FirstOrDefault(row => row.Option.Id == savedId) ?? SavedRow(provider, savedId) : null;
		if (_marked is not null && !ReferenceEquals(_marked, saved)) { _marked.Marked(false); _marked = null; }
		ClearVoices();
		if (saved is not null) { _rows.Add(saved); }
		if (!string.IsNullOrEmpty(En_Search.Text)) { En_Search.Text = ""; }
		ShowBlock(error);
		ProjectRows();
		if (_marked is null && saved is not null) { Mark(saved); }
		ShowMarked();
		ApplyZones();
	}

	private void ProjectRows()
	{
		if (_closed) { return; }
		string query = En_Search.Text?.Trim() ?? "";
		List<VoiceRow> wanted = _rows.Where(row =>
			(_language.Length == 0 || row.Option.Language == _language || row.Option.Languages?.Contains(_language) == true) && (query.Length == 0 || (_typed && row.Option.Id == query) || CultureInfo.CurrentCulture.CompareInfo.IndexOf(row.Name + " " + row.Option.Language + " " + string.Join(" ", row.Option.Languages ?? []), query, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0)).ToList();
		int shown = wanted.Count(row => !row.IsExtra);
		// On a provider that takes typed IDs, text that is no voice's ID is offered as the last row.
		if (_typed && _state == ListState.Ready && query.Length > 0 && !_rows.Any(row => row.Option.Id == query))
		{
			if (_typedRow?.Option.Id != query)
			{
				DropTypedRow();
				_typedRow = new(new(query, query)) { IsTypedId = true };
			}
			wanted.Add(_typedRow);
		}
		else { DropTypedRow(); }
		for (int i = 0; i < wanted.Count; i++)
		{
			if (i < _visible.Count && ReferenceEquals(_visible[i], wanted[i])) { continue; }
			int old = _visible.IndexOf(wanted[i]);
			if (old >= 0) { _visible.Move(old, i); } else { _visible.Insert(i, wanted[i]); }
		}
		while (_visible.Count > wanted.Count) { _visible.RemoveAt(_visible.Count - 1); }
		bool filtered = query.Length > 0 || _language.Length > 0;
		bool partial = _voices?.Partial == true;
		Lbl_Voices.Text = _state == ListState.Ready || _catalogCount > 0 ? $"{i18n.Translate("Voices")} · {(filtered ? $"{shown}/{_catalogCount}" : _catalogCount.ToString(CultureInfo.CurrentCulture))}{(partial ? "+" : "")}" : i18n.Translate("Voices");
		bool noMatch = _state == ListState.Ready && filtered && shown == 0 && _catalogCount > 0;
		ListNote.IsVisible = noMatch;
		Lbl_NoteMore.IsVisible = noMatch && partial;
		Btn_NoteMore.IsVisible = noMatch && _voices?.Continuation is not null;
		ApplyZones();
	}

	private void DropTypedRow()
	{
		if (_typedRow is null) { return; }
		if (ReferenceEquals(_marked, _typedRow))
		{
			_marked.Marked(false);
			_marked = null;
			ShowMarked();
		}
		_typedRow = null;
	}

	private void Mark(VoiceRow row)
	{
		_reveal = null;
		ShowNotice(null);
		if (ReferenceEquals(row, _marked)) { return; }
		_marked?.Marked(false);
		_marked = row;
		row.Marked(true);
		ShowMarked();
	}

	// Use is enabled only when it would change something: another provider, or another voice than the saved one.
	private void ShowMarked()
	{
		if (_closed) { return; }
		bool can = _marked is not null && _view == SheetView.Voices && (_provider != TtsProviders.Current || _marked.Option.Id != SavedId(_provider, _voices));
		Btn_Use.IsEnabled = can;
		Btn_Use.Text = can ? string.Format(i18n.Translate("Use {0}"), _marked!.Name) : i18n.Translate("Use this voice");
	}

	private async Task ListenAsync(VoiceRow row)
	{
		if (_closed) { return; }
		ShowNotice(null);
		if (row.IsPreviewing) { StopSample(); return; }
		int listen = ++_listen;
		StopSample(invalidate: false);
		ITtsProvider provider = _provider;
		SpeechSettings saved = provider.Capture();
		if (_session.IsReading && !_session.IsPreview)
		{
			await LowerKeyboardAsync();
			if (_closed || listen != _listen) { return; }
			string confirm = i18n.Translate("Stop reading and listen");
			if (await PopupsHandle.PopDisplayAsync(confirm, row.Name, [confirm, i18n.Translate("Cancel")]) != confirm) { return; }
		}
		if (_closed || listen != _listen) { return; }
		if (_voices?.Check?.Invoke(row.Option.Id) is { } error) { ShowNotice(error); return; }
		using CancellationTokenSource request = new();
		_sample = request;
		try
		{
			Locale? locale = null;
			if (provider.Id == "device" && row.Option.Id.Length > 0)
			{
				locale = (await TextToSpeech.Default.GetLocalesAsync().WaitAsync(request.Token)).FirstOrDefault(value =>
					value.Id == row.Option.Id || value.Id.Length == 0 && value.Name == row.Option.Id);
			}
			if (_closed || listen != _listen || request.IsCancellationRequested) { return; }
			SpeechSettings draft = new(saved.ProviderId, saved.Model, row.Option.Id, row.Name, saved.Endpoint, saved.Region,
				saved.Language, saved.InputLimit, saved.LimitInBytes, saved.VerifiedLimit,
				Task.FromResult(locale), saved.CredentialAsync(CancellationToken.None));
			_preview = row;
			Task playing = _session.PreviewAsync(provider, draft, _sampleLanguage);
			_previewGeneration = _session.Generation;
			Session_Changed();
			await playing;
			if (_closed || listen != _listen) { return; }
			if (_session.TakeError() is { } failure) { ShowNotice(failure); }
		}
		catch (OperationCanceledException) { }
		catch (Exception ex)
		{
			Debug.WriteLine($"[VoiceSheet] sample: {ex.GetType().Name}");
			if (!_closed && listen == _listen) { ShowNotice(TtsFailure.Message(TtsFailureKind.Unknown)); }
		}
		finally
		{
			if (_sample == request)
			{
				_sample = null;
				_preview?.Preview("");
				_preview = null;
				_previewGeneration = null;
			}
		}
	}

	private void StopSample(bool invalidate = true)
	{
		if (invalidate) { _listen++; }
		_sample?.Cancel();
		if (_previewGeneration == _session.Generation && _session.IsPreview) { _session.Stop(); }
		_previewGeneration = null;
		_preview?.Preview("");
		_preview = null;
	}

	// The playing row's sub-line shows the phase.
	private void Session_Changed()
	{
		if (_closed || _preview is null || _previewGeneration != _session.Generation) { return; }
		_preview.Preview(_session.IsReading ? _session.Phase : "");
	}

	// Marking keeps the keyboard up: Use stays visible above it.
	private void Item_SelectionChanged(object? sender, SelectionChangedEventArgs e)
	{
		if (_closed) { return; }
		if (e.CurrentSelection.FirstOrDefault() is not VoiceRow row) { return; }
		Items.SelectedItem = null;
		if (_view == SheetView.Voices) { Mark(row); }
	}

	private async void Provider_Tapped(object? sender, TappedEventArgs e)
	{
		if (_closed || _view != SheetView.Voices) { return; }
		_reveal = null;
		StopSample();
		List<ListPicker.Option> opening = [];
		Choices.ItemsSource = opening;
		ShowView(SheetView.Providers);
		await LowerKeyboardAsync();
		if (_closed || _view != SheetView.Providers || !ReferenceEquals(Choices.ItemsSource, opening)) { return; }
		ITtsProvider current = TtsProviders.Current;
		IReadOnlyList<ITtsProvider> all = TtsProviders.All;
		TtsAccess[] access = await Task.WhenAll(all.Select(TtsProviders.AccessAsync));
		if (_closed || _view != SheetView.Providers || !ReferenceEquals(Choices.ItemsSource, opening)) { return; }
		List<ListPicker.Option> rows = [.. all.Select((provider, i) =>
		{
			string inUse = provider == current ? i18n.Translate("In use") : "";
			string accessText = AccessValue(provider, access[i]).Text;
			string subtitle = inUse.Length > 0 && accessText.Length > 0 ? Dot + accessText : accessText;
			return new ListPicker.Option(provider.Name, subtitle, provider == _provider, i < all.Count - 1, inUse.Length > 0 || accessText.Length > 0 ? 58 : ListPicker.RowHeight) { SubtitleLead = inUse };
		})];
		Choices.ItemsSource = rows;
		_host?.Refit(_compact || _searching);
	}

	private async void Language_Tapped(object? sender, TappedEventArgs e)
	{
		if (_closed || _view != SheetView.Voices || _languages.Count == 0) { return; }
		StopSample();
		List<ListPicker.Option> rows = [new(i18n.Translate("All"), "", _language.Length == 0, true, ListPicker.RowHeight), .. _languages.Select((language, i) => new ListPicker.Option(language, "", language == _language, i < _languages.Count - 1, ListPicker.RowHeight))];
		Choices.ItemsSource = rows;
		ShowView(SheetView.Languages);
		await LowerKeyboardAsync();
	}

	private void Back_Clicked(object? sender, EventArgs e)
	{
		if (_closed || _view == SheetView.Voices) { return; }
		ShowView(SheetView.Voices);
	}

	private async void Choice_SelectionChanged(object? sender, SelectionChangedEventArgs e)
	{
		if (_closed || e.CurrentSelection.FirstOrDefault() is not ListPicker.Option row || Choices.ItemsSource is not List<ListPicker.Option> rows) { return; }
		Choices.SelectedItem = null;
		int index = rows.IndexOf(row);
		if (index < 0) { return; }
		if (_view == SheetView.Languages)
		{
			// Refresh can replace the catalog while this picker is open; the displayed row keeps its own value.
			string language = index == 0 ? "" : row.Text;
			if (language.Length > 0 && !_languages.Contains(language))
			{
				ShowView(SheetView.Voices);
				return;
			}
			_language = language;
			ShowLanguage();
			ProjectRows();
			ShowView(SheetView.Voices);
			return;
		}
		if (_view != SheetView.Providers) { return; }
		ITtsProvider picked = TtsProviders.All[index];
		bool changed = picked != _provider;
		if (changed)
		{
			_load++;
			_catalog?.Cancel();
			_provider = picked;
			_returnDraft = null;
			_voices = null;
			_own = false;
			ClearVoices();
			if (!string.IsNullOrEmpty(En_Search.Text)) { En_Search.Text = ""; }
			_state = ListState.Loading;
			ShowBlock();
			Lbl_ProviderName.Text = picked.Name;
			Lbl_Mark.Text = TtsProviders.Glyph(picked.Id);
			ShowScope();
			ProjectRows();
		}
		ShowView(SheetView.Voices);
		if (changed) { await LoadVoicesAsync(); }
	}

	// The Access row and the Set up buttons open the provider's page; the draft survives the trip.
	private void Access_Tapped(object? sender, TappedEventArgs e) => SetUp_Clicked(sender, e);

	private void SetUp_Clicked(object? sender, EventArgs e)
	{
		if (_closed || !_canSetUp || _access == TtsAccess.NotNeeded || _view != SheetView.Voices || _host is not { IsClosing: false }) { return; }
		ChoiceOption? draft = _marked?.Option;
		if (draft?.Id == _voices?.SelectedId) { draft = null; }
		string? manual = _typed ? En_Search.Text ?? "" : null;
		CloseWork();
		_close(new(_provider, draft ?? _returnDraft?.Voice, manual ?? _returnDraft?.Manual, _own));
	}

	// The block's button: Set up while the provider is missing its access, Try again or Refresh otherwise.
	private void BlockPrimary_Clicked(object? sender, EventArgs e)
	{
		if (_state == ListState.Missing) { SetUp_Clicked(sender, e); }
		else { Refresh_Clicked(sender, e); }
	}

	private void Search_FocusChanged(object? sender, FocusEventArgs e)
	{
		if (_closed) { return; }
		if (e.IsFocused) { _reveal = null; }
#if IOS
		// UIKit clears focus before the keyboard gives the sheet its original viewport back.
		if (!e.IsFocused && _searchKeyboard) { return; }
#endif
		SetSearching(e.IsFocused);
	}

	private void SetSearching(bool searching)
	{
		if (_searching == searching) { return; }
		_searching = searching;
		ApplyZones();
		UpdateCompactLayout();
		_host?.Refit(_compact || searching);
	}

	private void Search_Changed(object? sender, TextChangedEventArgs e)
	{
		Btn_Clear.IsVisible = !string.IsNullOrEmpty(e.NewTextValue);
		ShowNotice(null);
		ProjectRows();
	}
	private void Clear_Clicked(object? sender, EventArgs e) { if (!_closed) { En_Search.Text = ""; } }
	// The return key and the head's keyboard-down button lower the keyboard and keep the text and the filtered list.
	private async void LowerKeyboard_Requested(object? sender, EventArgs e) => await LowerKeyboardAsync();

	private void Sample_Tapped(object? sender, TappedEventArgs e)
	{
		if (_closed || e.Parameter is not string language || language == _sampleLanguage) { return; }
		_sampleLanguage = language;
		ShowSample();
		StopSample();
	}

	private async void Scope_Tapped(object? sender, TappedEventArgs e)
	{
		bool own = e.Parameter as string == "own";
		if (_closed || own == _own) { return; }
		StopSample();
		ShowNotice(null);
		_own = own;
		ShowScope();
		await LoadVoicesAsync(refresh: true);
	}

	private async void Listen_Clicked(object? sender, EventArgs e)
	{
		_reveal = null;
		// A view switch in progress has already stopped the sample; a Listen on the leaving list must not start a new one.
		if (sender is BindableObject { BindingContext: VoiceRow row } && _view == SheetView.Voices) { await ListenAsync(row); }
	}
	private async void Refresh_Clicked(object? sender, EventArgs e)
	{
		if (_closed) { return; }
		StopSample();
		ShowNotice(null);
		await LoadVoicesAsync(refresh: true);
	}
	private async void More_Clicked(object? sender, EventArgs e)
	{
		if (_closed) { return; }
		ShowNotice(null);
		await LoadVoicesAsync(more: true);
	}
	private void Notice_Clicked(object? sender, EventArgs e) => ShowNotice(null);

	private void Use_Clicked(object? sender, EventArgs e)
	{
		if (_closed || _committed || _view != SheetView.Voices || !Btn_Use.IsEnabled || _marked is not { } marked) { return; }
		if (_voices?.Check?.Invoke(marked.Option.Id) is { } error) { ShowNotice(error); return; }
		_committed = true;
		_provider.Save("voice", marked.Option.Id, marked.Name);
		App.SaveSetting("tts.provider", _provider.Id);
		Done_Clicked(sender, e);
	}

	private void Done_Clicked(object? sender, EventArgs e)
	{
		if (_closed) { return; }
		CloseWork();
		_close(null);
	}
}
