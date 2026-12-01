using System.Globalization;
using System.Text.Json.Nodes;
using HerdrRemote;
using HerdrRemote.Pages;
using HerdrRemote.Remote;
using Languages;
using Arrangement = HerdrRemote.Pages.Arrange;

namespace Popups;

// Where to move a pane, in one space: New tab (a last tab of its own), Other space…, No space, then each tab with its large layout
// map (tabs holding only mod panes too), where tapping a piece places the pane beside it (Arrange then asks the side). The moving
// pane and its descendants (tree) are marked and cannot be picked, nor can a piece that fills its tab alone (a tab's root is never
// split); the sheet's title says what is being moved, so the taps mean "here", not "open".
public sealed class MoveSheet : ContentView
{
	public enum Act { NewTab, OtherSpace, Beside, NoSpace }

	// Beside: Value = the block to place it next to; NewTab, OtherSpace and NoSpace: Value is empty.
	public sealed record Pick(Act Act, string Value);

	private readonly Action<Pick?> _close;

	private MoveSheet(AgentSpace space, JsonObject? document, AgentTerminal pane, IReadOnlySet<string> tree, bool newTab, bool noSpace, bool otherSpace, Action<Pick?> close)
	{
		_close = close;
		IReadOnlySet<string> live = App.Herdr.Agents.Terminals.Keys.ToHashSet();
		Grid head = new() { Style = App.Res<Style>("Sht.Head") };
		VerticalStackLayout titles = new() { VerticalOptions = LayoutOptions.Center };
		titles.Add(new Label { Style = App.Res<Style>("Sht.Title"), Text = string.Format(i18n.Translate("Move «{0}»"), Arrangement.PaneName(pane)), MaxLines = 1, LineBreakMode = LineBreakMode.TailTruncation });
		titles.Add(new Label { Style = App.Res<Style>("Lst.Sub"), Text = i18n.Translate("Choose where") });
		head.Add(titles);
		Button cancel = new() { Style = App.Res<Style>("Sht.Action"), Text = i18n.Translate("Cancel") };
		cancel.Clicked += (_, _) => _close(null);
		head.Add(cancel, 1);
		VerticalStackLayout body = new() { Children = { head } };
		if (newTab) { body.Add(Line(i18n.Translate("New tab"), new Pick(Act.NewTab, ""))); }
		if (otherSpace) { body.Add(Line(i18n.Translate("Other space…"), new Pick(Act.OtherSpace, ""))); }
		if (noSpace) { body.Add(Line(i18n.Translate("No space"), new Pick(Act.NoSpace, ""))); }
		body.Add(new Label { Style = App.Res<Style>("PSheet.Space"), Text = space.Name });
		// The tabs by number: a listed tab by its row, and a tab of the document holding only mod panes by its number and name.
		List<JsonObject> tabs = document is null ? [] : [.. HerdrLayout.Tabs(document)];
		List<(int Number, View? Mark, string Name, JsonObject? Root)> shown = [.. space.Tabs.Select(tab => (tab.Number, (View?)Arrangement.Mark(Arrangement.TabMark(tab)), Arrangement.TabName(tab), tab.Root))];
		for (int i = 0; i < tabs.Count; i++)
		{
			if (space.Tabs.Exists(tab => tab.Id == HerdrLayout.Id(tabs[i])) || tabs[i]["root"] is not JsonObject root || !HerdrLayout.HasPane(root, live.Contains)) { continue; }
			string name = tabs[i]["name"] is JsonValue value && value.TryGetValue(out string? named) && named.Length > 0 ? named : (i + 1).ToString(CultureInfo.CurrentCulture);
			shown.Add((i + 1, null, name, root));
		}
		int digits = shown.Select(tab => tab.Number).DefaultIfEmpty(1).Max().ToString(CultureInfo.CurrentCulture).Length;
		foreach ((int number, View? mark, string name, JsonObject? root) in shown.OrderBy(tab => tab.Number)) { Add(body, number, mark, name, root, live, tree, digits); }
		Content = new ScrollView { Content = body };
	}

	// One tab: its number, mark and name, then its large map. A live terminal outside the tree or a mod pane can be picked, unless
	// it fills its tab alone.
	private void Add(VerticalStackLayout body, int number, View? mark, string name, JsonObject? root, IReadOnlySet<string> live, IReadOnlySet<string> tree, int digits)
	{
		Grid named = new() { Style = App.Res<Style>("PSheet.TabOpen") };
		named.Add(new Label { Style = App.Res<Style>("Row.PaneIndex"), Text = number.ToString(CultureInfo.CurrentCulture).PadLeft(digits), HorizontalTextAlignment = TextAlignment.End });
		if (mark is not null) { named.Add(mark, 1); }
		named.Add(new Label { Style = App.Res<Style>("PSheet.TabName"), Text = name }, 2);
		body.Add(new Grid { Style = App.Res<Style>("PSheet.Tab"), Children = { named } });
		if (root is null) { return; }
		string? Label(LayoutCell cell) => cell.Terminal is { } t ? App.Herdr.Agents.Terminals.GetValueOrDefault(t) is { } terminal ? Arrangement.PaneName(terminal) : null : HerdrLayout.Walk(root).FirstOrDefault(node => HerdrLayout.Id(node) == cell.Id)?["content"]?["mod"] is JsonValue mod && mod.TryGetValue(out string? modName) ? modName : null;
		bool Mine(LayoutCell cell) => cell.Terminal is { } t && tree.Contains(t);
		bool Pickable(LayoutCell cell) => !Mine(cell) && (cell.Terminal is null || live.Contains(cell.Terminal)) && HerdrLayout.Parent(root, cell.Id) is not null;
		body.Add(new LayoutMap(root, Label, Mine, Pickable, cell => _close(new Pick(Act.Beside, cell.Id))));
	}

	// Opens the sheet for moving pane (with its tree) within space, drawn from document (that space's object in the layout);
	// newTab offers a tab of its own; noSpace offers taking it out of every space; otherSpace offers the other spaces.
	internal static Task<Pick?> PopAsync(AgentSpace space, JsonObject? document, AgentTerminal pane, IReadOnlySet<string> tree, bool newTab, bool noSpace, bool otherSpace, Func<ContentPage, Layout, bool>? CanInsert = null) => PopupsHandle.PopBottomSheetAsync<Pick?>(close => new MoveSheet(space, document, pane, tree, newTab, noSpace, otherSpace, close), CanInsert: CanInsert);

	// A list row: a choice when pick is set, a muted note otherwise.
	private View Line(string text, Pick? pick)
	{
		Grid row = new() { Style = App.Res<Style>("Lst.Row") };
		row.Add(new Label { Style = App.Res<Style>(pick is null ? "Lst.Note" : "Lst.Title"), Text = text, VerticalOptions = LayoutOptions.Center }, 1);
		if (pick is not null)
		{
			SemanticProperties.SetDescription(row, text);
			TapGestureRecognizer tap = new();
			tap.Tapped += (_, _) => _close(pick);
			row.GestureRecognizers.Add(tap);
		}
		return row;
	}
}
