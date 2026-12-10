using HerdrRemote.Services;
using Languages;

namespace HerdrRemote.Pages;

// Render DictationSession and raise user actions: send, discard, or editor focus.
public partial class DictationDraft : ContentView
{
	// Marks, in the read-only text, the point where the dictated words go.
	private const string Mark = "\u258F";
	private bool _setting;
	// The editor shows the session's text with the mark, read-only, while it listens or transcribes.
	private bool _live;
	// The point where the words go, as last shown: it places the mark and tells which side of it a tap fell on.
	private int _liveAt;
	// While live the words enter letter by letter: the text to show, how much of it before the mark is shown so far, and
	// the timer that shows more. A step shows a sixth of what is left every 33 ms, so new words are complete in about the
	// 0.4 s the server takes to send the next ones, at 30 changes a second.
	private const int TypingSteps = 6;
	private static readonly TimeSpan TypingStep = TimeSpan.FromMilliseconds(33);
	private readonly IDispatcherTimer _typing;
	private string _liveText = "";
	private int _liveShown;
	// A tap on the text while live: the touched offset, counted from the start when before the mark, from the end otherwise.
	private (int Offset, bool FromEnd)? _tapped;
	private bool _focusWhenEditing;
	private DictationState _state = DictationState.Closed;
	private readonly Thickness _cardPadding;
#if IOS
	// The observation of the platform editor's size, replaced with its handler.
	private IDisposable? _sized;
#endif

	public DictationDraft()
	{
		InitializeComponent();
		_cardPadding = Card.Padding;
		_typing = Dispatcher.CreateTimer();
		_typing.Interval = TypingStep;
		_typing.Tick += (_, _) => Type();
		ApplyLanguage();
		// The platform view can get its size after the text was put in it (the draft shown again on returning to the pane, the
		// box growing): the point is brought into view when that size arrives. With focus the platform does it itself.
		Field.HandlerChanged += (_, _) =>
		{
#if IOS
			_sized?.Dispose();
			_sized = null;
			if (Field.Handler?.PlatformView is UIKit.UITextView view)
			{
				CoreGraphics.CGSize size = view.Bounds.Size;
				// A scroll changes the bounds' origin only; that is not a new size.
				_sized = view.AddObserver("bounds", Foundation.NSKeyValueObservingOptions.New, _ =>
				{
					if (view.Bounds.Size == size) { return; }
					size = view.Bounds.Size;
					if (!Field.IsFocused) { Reveal(Caret); }
				});
			}
#elif ANDROID
			if (Field.Handler?.PlatformView is Android.Widget.EditText edit)
			{
				// No full-screen landscape editor (it would cover the terminal), as the Find field.
				edit.ViewAttachedToWindow += (_, _) => edit.ImeOptions |= (Android.Views.InputMethods.ImeAction)Android.Views.InputMethods.ImeFlags.NoExtractUi;
				// A drag on text that can scroll moves the text, not the overlay that holds the draft.
				edit.Touch += (_, e) =>
				{
					if (e.Event?.ActionMasked == Android.Views.MotionEventActions.Down)
					{
						edit.Parent?.RequestDisallowInterceptTouchEvent(edit.CanScrollVertically(1) || edit.CanScrollVertically(-1));
					}
					e.Handled = false;
				};
				edit.LayoutChange += (_, e) =>
				{
					bool resized = e.Right - e.Left != e.OldRight - e.OldLeft || e.Bottom - e.Top != e.OldBottom - e.OldTop;
					if (resized && !Field.IsFocused) { Reveal(Caret); }
				};
			}
#endif
		};
	}

	internal void FitActions(double viewportWidth, double viewportHeight)
	{
		if (viewportWidth <= 0 || viewportHeight <= 0) { return; }
		// At the end of the scroll, trailing whitespace must not take room from the action row.
		double actionHeight = Actions.Measure(Math.Max(0, viewportWidth - _cardPadding.HorizontalThickness), double.PositiveInfinity).Height;
		double bottom = Math.Clamp(viewportHeight - actionHeight, 0, _cardPadding.Bottom);
		if (Card.Padding.Bottom != bottom)
		{
			Card.Padding = new Thickness(_cardPadding.Left, _cardPadding.Top, _cardPadding.Right, bottom);
		}
	}

	// Send the draft (the paste), then Enter when asked; while listening, listening stops first.
	public event Action<bool>? SendTapped;

	public event Action? DiscardTapped;

	public event Action? LanguageTapped;

	public event Action? RetryTapped;

	// A tap on the text while it listens: stop listening, then the editor takes focus.
	public event Action? LiveTapped;

	public bool IsFieldFocused => Field.IsFocused;

	// Where the next dictated words go: the editor's cursor, kept while the editor has no focus.
	public int Caret => _live ? _liveAt : Math.Clamp(Field.CursorPosition, 0, (Field.Text ?? "").Length);

	public void ApplyLanguage()
	{
		Field.Placeholder = i18n.Translate("Speak or type here");
		Btn_Send.Text = i18n.Translate("Send");
		Btn_SendEnter.Text = i18n.Translate("Send and Enter");
		Btn_Retry.Text = i18n.Translate("Retry");
		SemanticProperties.SetDescription(Btn_Discard, i18n.Translate("Discard"));
		SemanticProperties.SetDescription(Btn_Language, i18n.Translate("Dictation language"));
		SemanticProperties.SetDescription(Field, i18n.Translate("Dictation"));
	}

	// Render only when displayed session values change.
	internal void Render(DictationSession session)
	{
		DictationState state = session.State;
		_state = state;
		IsVisible = state != DictationState.Closed;
		if (state == DictationState.Closed)
		{
			_focusWhenEditing = false;
			if (_live) { EndLive("", 0); }
			return;
		}
		bool listening = state == DictationState.Listening;
		bool transcribing = state == DictationState.Transcribing;
		Lbl_State.Text = listening ? i18n.Translate("Listening…") : transcribing ? i18n.Translate("Transcribing…") : i18n.Translate("Editing — tap the mic to keep dictating");
		Meter.IsVisible = listening;
		Lbl_Time.IsVisible = listening;
		if (listening)
		{
			TimeSpan elapsed = session.Elapsed;
			Lbl_Time.Text = $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}";
			Lbl_Time.SetAppThemeColor(Label.TextColorProperty, App.Res<Color>(session.NearLimit ? "Work" : "Ink2"), App.Res<Color>(session.NearLimit ? "WorkDark" : "Ink2Dark"));
		}
		Btn_Language.Text = session.LanguageChip;
		Lbl_Provider.Text = session.ProviderName;
		StatusRow.IsVisible = session.Status.Length > 0;
		Lbl_Status.Text = session.Status;
		Lbl_Status.SetAppThemeColor(Label.TextColorProperty, App.Res<Color>(session.StatusIsError ? "Need" : "Ink2"), App.Res<Color>(session.StatusIsError ? "NeedDark" : "Ink2Dark"));
		Btn_Retry.IsVisible = session.CanRetry;
		string text = session.Text;
		if (listening || transcribing) { ShowLive(text, session.InsertAt); }
		else if (_live) { EndLive(text, session.TakeLanding()); }
		else if (Field.Text != text) { SetField(text, session.TakeLanding()); }
		bool any = text.Trim().Length > 0;
		Btn_Send.IsEnabled = Btn_SendEnter.IsEnabled = any && !transcribing;
		if (_focusWhenEditing && state == DictationState.Editing) { FocusWhenEditing(); }
	}

	// The level meter: five bars lit by the input level, the lowest first.
	public void ShowLevel(float level)
	{
		if (!Meter.IsVisible) { return; }
		for (int i = 0; i < Meter.Children.Count; i++)
		{
			if (Meter.Children[i] is BoxView bar) { bar.Opacity = level * 5 > i + 0.4 ? 1 : 0.25; }
		}
	}

	// The same editor while it listens or transcribes: the whole text, read-only, with the mark where the words go, scrolled
	// so that point stays in view.
	private void ShowLive(string text, int at)
	{
		at = Math.Clamp(at, 0, text.Length);
		if (!_live)
		{
			_live = true;
			_tapped = null;
			_liveText = text;
			_liveAt = at;
			_liveShown = at;
			if (Field.IsFocused)
			{
				_ = Field.HideSoftInputAsync(CancellationToken.None);
				Field.Unfocus();
			}
			Field.IsReadOnly = true;
			Cover.IsVisible = true;
		}
		// What is already shown and has not changed stays; the rest enters from there.
		_liveShown = Math.Min(_liveShown, text.AsSpan(0, at).CommonPrefixLength(_liveText.AsSpan(0, _liveAt)));
		_liveText = text;
		_liveAt = at;
		Type();
	}

	// Shows the next letters of the live text, and stops the timer when all of them are shown.
	private void Type()
	{
		_liveShown += (_liveAt - _liveShown + TypingSteps - 1) / TypingSteps;
		string shown = string.Concat(_liveText.AsSpan(0, _liveShown), Mark, _liveText.AsSpan(_liveAt));
		if (Field.Text != shown) { SetField(shown, _liveShown); }
		if (_liveShown < _liveAt) { _typing.Start(); } else { _typing.Stop(); }
	}

	// Editing returns: the text without the mark, the cursor at the touched point or where the session left the words.
	private void EndLive(string text, int landed)
	{
		_live = false;
		_typing.Stop();
		Field.IsReadOnly = false;
		Cover.IsVisible = false;
		int caret = _tapped is not { } tap ? landed : tap.FromEnd ? text.Length - tap.Offset : tap.Offset;
		_tapped = null;
		SetField(text, Math.Clamp(caret, 0, text.Length));
	}

	// Every text the view puts in the editor comes with its cursor, shown in view.
	private void SetField(string text, int caret)
	{
		_setting = true;
		Field.Text = text;
		_setting = false;
		Field.CursorPosition = caret;
		Field.SelectionLength = 0;
		Reveal(caret);
	}

	// Scroll the editor's own text so the character at this offset is visible.
	private void Reveal(int offset)
	{
#if IOS
		if (Field.Handler?.PlatformView is UIKit.UITextView view)
		{
			// The point is the native selection too, as on Android, so the caret never depends on a property change.
			Foundation.NSRange point = new(Math.Min(offset, (int)view.TextStorage.Length), 0);
			UIKit.UIView.PerformWithoutAnimation(() =>
			{
				view.SelectedRange = point;
				view.LayoutIfNeeded();
				view.ScrollRangeToVisible(point);
			});
		}
#elif ANDROID
		// Android brings the selection into view when it draws a changed text, so the point is set as the native selection too.
		if (Field.Handler?.PlatformView is Android.Widget.EditText edit)
		{
			int point = Math.Min(offset, edit.Length());
			edit.SetSelection(point);
			edit.BringPointIntoView(point);
		}
#endif
	}

	// The text offset under a point of the editor, or null when the platform cannot tell.
	private int? OffsetAt(Point point)
	{
#if IOS
		if (Field.Handler?.PlatformView is UIKit.UITextView view && view.GetClosestPositionToPoint(new CoreGraphics.CGPoint(point.X, point.Y)) is { } position)
		{
			return (int)view.GetOffsetFromPosition(view.BeginningOfDocument, position);
		}
#elif ANDROID
		if (Field.Handler?.PlatformView is Android.Widget.EditText edit)
		{
			float density = edit.Resources?.DisplayMetrics?.Density ?? 1;
			return edit.GetOffsetForPosition((float)point.X * density, (float)point.Y * density);
		}
#endif
		return null;
	}

	public void FocusWhenEditing()
	{
		_focusWhenEditing = _state != DictationState.Editing;
		if (_focusWhenEditing) { return; }
		Field.Focus();
	}

	private void Field_TextChanged(object? sender, TextChangedEventArgs e)
	{
		if (_setting || _state != DictationState.Editing) { return; }
		App.Dictation.SetText(e.NewTextValue ?? "");
		bool any = (e.NewTextValue ?? "").Trim().Length > 0;
		Btn_Send.IsEnabled = Btn_SendEnter.IsEnabled = any;
	}

	private void Live_Tapped(object? sender, TappedEventArgs e)
	{
		if (!_live) { return; }
		if (e.GetPosition(Field) is { } point && OffsetAt(point) is { } shown)
		{
			// The mark is not part of the draft: offsets after it move back by its length.
			int length = Math.Max(0, (Field.Text ?? "").Length - Mark.Length);
			int offset = Math.Clamp(shown > _liveShown ? shown - Mark.Length : shown, 0, length);
			_tapped = offset < _liveShown ? (offset, false) : (length - offset, true);
		}
		LiveTapped?.Invoke();
	}
	private void Send_Clicked(object? sender, EventArgs e) => SendTapped?.Invoke(false);
	private void SendEnter_Clicked(object? sender, EventArgs e) => SendTapped?.Invoke(true);
	private void Discard_Clicked(object? sender, EventArgs e) => DiscardTapped?.Invoke();
	private void Language_Clicked(object? sender, EventArgs e) => LanguageTapped?.Invoke();
	private void Retry_Clicked(object? sender, EventArgs e) => RetryTapped?.Invoke();
}
