using HerdrRemote.Services;
using Languages;
using Popups;

namespace HerdrRemote.Pages;

// Dictation engine ("device", your server or cloud), language, and model settings use stt.provider, stt.lang,
// and stt.{id}.model. They do not change the reading voice (tts.provider). Your server keeps its own address
// (stt.selfhosted.base_url) and its own key. The user's own words (stt.terms) and banned phrases (stt.banned) apply to every engine.
public partial class Dictation : ContentPage
{
	private readonly BusyRunner _run;
	private int _load;

	public Dictation()
	{
		InitializeComponent();
		_run = new(IsBusyBox);
		App.ApplyKeyboardSafeArea(this);
	}

	// "Device · Automatic": the line of the Settings row.
	internal static string Summary() => $"{SttProviders.Current.Name} · {LanguageName(SttProviders.LanguageSetting)}";

	private static string LanguageName(string setting) => setting switch
	{
		"es-US" => i18n.Translate("Spanish (United States)"),
		"en-US" => i18n.Translate("English (United States)"),
		_ => i18n.Translate("Automatic"),
	};

	protected override async void OnAppearing()
	{
		base.OnAppearing();
		Header.AttachReading();
		Header.TitleText = i18n.Translate("Dictation");
		Lbl_Note.Text = i18n.Translate("Dictation with the phone never leaves it. A provider uploads the recording when you stop. Your server also receives each phrase while you speak.");
		await ShowAsync();
	}

	protected override void OnDisappearing()
	{
		_load++;
		Header.DetachReading();
		base.OnDisappearing();
	}

	private async Task ShowAsync()
	{
		int load = ++_load;
		Dictionary<string, bool?> keys = await TtsProviders.SavedKeysAsync();
		if (load != _load) { return; }
		ISpeechToText current = SttProviders.Current;
		List<InfoRow> rows =
		[
			new(current.Id == "device" ? "\uE972" : TtsProviders.Glyph(current.Id), i18n.Translate("Dictation provider"), current.Name, false, KeyLine(current, keys), Chevron: true, Key: "provider"),
			new("", i18n.Translate("Dictation language"), LanguageName(SttProviders.LanguageSetting), true, Chevron: true, Key: "lang"),
		];
		if (current.Id == "openai") { rows.Add(new("", i18n.Translate("Model"), SttProviders.Model("openai"), true, Chevron: true, Key: "model")); }
		if (current == SttProviders.SelfHosted)
		{
			bool? saved = await TtsProviders.KeySavedAsync(SelfHostedStt.KeyId);
			if (load != _load) { return; }
			rows.Add(new("", i18n.Translate("Base URL"), SelfHostedStt.BaseUrl, true, Chevron: true, Key: "base_url"));
			rows.Add(new("", i18n.Translate("API key"), KeyState(saved), true, Chevron: true, Key: "key"));
			rows.Add(new("", i18n.Translate("Model"), SelfHostedStt.Model.Length > 0 ? SelfHostedStt.Model : i18n.Translate("Server default"), true, Chevron: true, Key: "server_model"));
		}
		rows.Add(new("", i18n.Translate("Your words"), Count(DictationTerms.Own), true, Chevron: true, Key: "terms"));
		rows.Add(new("", i18n.Translate("Banned phrases"), Count(DictationBanned.List), true, Chevron: true, Key: "banned"));
		Rows.SetItems(rows);
	}

	private static string KeyLine(ISpeechToText provider, IReadOnlyDictionary<string, bool?> keys) => provider == SttProviders.SelfHosted ? "" : !provider.NeedsKey ? i18n.Translate("No key needed") : KeyState(keys.GetValueOrDefault(provider.Id));

	private static string KeyState(bool? saved) => i18n.Translate(saved switch { true => "Key saved", false => "No key saved", _ => "Key status unavailable" });

	private static string Count(string list) => DictationTerms.Split(list).Count().ToString(System.Globalization.CultureInfo.CurrentCulture);

	private async void Rows_Tapped(object? sender, TappedEventArgs e)
	{
		if (sender is not BindableObject { BindingContext: InfoRow row }) { return; }
		await _run.RunAsync("Dictation", async () =>
		{
			switch (row.Key)
			{
				case "provider": await PickProviderAsync(); break;
				case "lang": await PickLanguageAsync(); break;
				case "model": await PickModelAsync(); break;
				case "base_url":
					await EditAsync(i18n.Translate("Base URL"), SelfHostedStt.BaseUrl, i18n.Translate("e.g. https://stt.example.com"), "stt.selfhosted.base_url", SelfHostedTts.CheckBaseUrl);
					break;
				case "server_model":
					await EditAsync(i18n.Translate("Model"), SelfHostedStt.Model, i18n.Translate("Leave it empty to use the server's model."), "stt.selfhosted.model");
					break;
				case "terms":
					await EditAsync(i18n.Translate("Your words"), DictationTerms.Own, i18n.Translate("Names the dictation should write as you do. Separate them with commas."), "stt.terms");
					break;
				case "banned":
					await EditAsync(i18n.Translate("Banned phrases"), DictationBanned.List, i18n.Translate("Phrases removed from every dictation. Separate them with commas."), "stt.banned");
					break;
				case "key":
					// The key is never put back in the field.
					await FormSheet.PopAsync(new(i18n.Translate("API key"), i18n.Translate("Save key"), async text =>
					{
						string key = text.Trim();
						if (key.Length == 0) { return new FormSheet.Outcome(i18n.Translate("Paste the API key first.")); }
						await App.SaveApiKeyAsync(SelfHostedStt.KeyId, key);
						return new FormSheet.Outcome(null, "");
					}, Hint: i18n.Translate("Paste your API key"), Secret: true));
					break;
			}
			await ShowAsync();
		}, showError: false);
	}

	private static async Task PickProviderAsync()
	{
		Dictionary<string, bool?> keys = await TtsProviders.SavedKeysAsync();
		List<string> items = [.. SttProviders.All.Select(p => p.NeedsKey ? $"{p.Name} · {KeyLine(p, keys)}" : p.Name)];
		string? picked = await PopupsHandle.PopListPickerAsync(items, i18n.Translate("Dictation provider"), items[SttProviders.All.ToList().IndexOf(SttProviders.Current)]);
		int index = picked is null ? -1 : items.IndexOf(picked);
		if (index < 0) { return; }
		ISpeechToText provider = SttProviders.All[index];
		App.SaveSetting("stt.provider", provider.Id);
		if (provider.NeedsKey && keys.GetValueOrDefault(provider.Id) != true)
		{
			string providers = i18n.Translate("Providers and keys");
			string? answer = await PopupsHandle.PopDisplayAsync(i18n.Translate("Dictation"), SttFailure.MissingKey(provider.Name), [providers, i18n.Translate("Cancel")]);
			if (answer == providers) { await App.GoToAsync("Providers"); }
		}
	}

	// A typed setting: FormSheet with the current value, its hint and Save; check keeps the sheet open with its error.
	private static async Task EditAsync(string title, string value, string hint, string setting, Func<string, string?>? check = null)
	{
		FormSheet.Form form = new(title, i18n.Translate("Save"), text =>
		{
			string typed = text.Trim();
			return Task.FromResult(typed.Length > 0 && check?.Invoke(typed) is { } error ? new FormSheet.Outcome(error) : new FormSheet.Outcome(null, typed));
		}, Hint: hint, Text: value);
		if (await FormSheet.PopAsync(form) is { } saved) { App.SaveSetting(setting, saved); }
	}

	private static async Task PickLanguageAsync()
	{
		string[] settings = ["auto", "es-US", "en-US"];
		List<string> items = [.. settings.Select(LanguageName)];
		string? picked = await PopupsHandle.PopListPickerAsync(items, i18n.Translate("Dictation language"), LanguageName(SttProviders.LanguageSetting));
		int index = picked is null ? -1 : items.IndexOf(picked);
		if (index >= 0) { App.SaveSetting("stt.lang", settings[index]); }
	}

	private static async Task PickModelAsync()
	{
		string[] models = ["gpt-4o-transcribe", "gpt-4o-mini-transcribe", "whisper-1"];
		string? picked = await PopupsHandle.PopListPickerAsync([.. models], i18n.Translate("Model"), SttProviders.Model("openai"));
		if (picked is not null) { App.SaveSetting("stt.openai.model", picked); }
	}

	private void Back_Clicked(object? sender, EventArgs e) => _ = App.GoToAsync("..");
}
