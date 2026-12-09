using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using HerdrRemote.Remote;
using HerdrRemote.Services;
using Languages;
using Popups;

namespace HerdrRemote.Pages;

// What the list or the pane header asked for: New space (the Spaces "+"), the new menu of a space (a space's "+", the pane's "+"),
// the menus of a space ("⋯" or a hold), a tab and an agent (a hold), Close pane (Address = the pane; the pane sheet and menu) and
// the pane menu (Address = the pane; the pane sheet's "⋯", or the pill's tap for a terminal no space holds) and Split right / Split
// down (Address = the pane; the pane sheet's first two buttons and the pane menu).
internal enum AskKind { NewSpace, New, Space, Tab, Agent, ClosePane, Pane, SplitRight, SplitDown, Move }

internal sealed record ArrangeAsk(AskKind Kind, string SpaceId = "", string TabId = "", string Address = "");

// Menu host: Open pushes or switches to a terminal; Pane is the current address (null on the list),
// and Size is the grid inherited by new terminals. Closing receives the full kill set before any kill,
// so the host can leave an affected pane first. Find and Read run the page's actions; Reading selects Read or Stop.
internal sealed record ArrangeHost(Func<string, Task> Open, string? Pane = null, (int Cols, int Rows)? Size = null,
	Func<IReadOnlyCollection<string>, Task>? Closing = null, Action? Find = null, Action? Read = null, Func<bool>? Reading = null,
	Func<ContentPage, Layout, bool>? CanInsert = null);

// Shared list, sidebar, and header actions: menus, sheets, terminal creation, splitting, renaming, and closing.
internal static class Arrange
{
	// One ask at a time: a second tap while a sheet or a start is under way does nothing.
	private static bool _busy;

	// The shared pieces of this connection (a new connection gets new ones); null while not connected.
	private static HerdrCreate? Create() => App.Herdr.State == SessionState.Connected ? App.Herdr.Creation : null;

	// Does what was asked; every failure ends in one dialog (the core's own words for its errors), never in a crash.
	public static async Task AskAsync(ArrangeHost host, ArrangeAsk ask)
	{
		if (_busy || Create() is not { } create) { return; }
		_busy = true;
		try
		{
			switch (ask.Kind)
			{
				case AskKind.NewSpace:
					await NewSpaceAsync(host, create);
					break;
				case AskKind.New:
					await NewMenuAsync(host, create, ask.SpaceId);
					break;
				case AskKind.Space:
					await SpaceMenuAsync(host, create, ask.SpaceId);
					break;
				case AskKind.Tab:
					await TabMenuAsync(host, create, ask.SpaceId, ask.TabId, ask.Address);
					break;
				case AskKind.Agent:
					await AgentMenuAsync(host, create, ask.Address);
					break;
				case AskKind.ClosePane:
					await ClosePaneAsync(host, create, ask.Address);
					break;
				case AskKind.Pane:
					await PaneMenuAsync(host, create, ask.Address);
					break;
				case AskKind.SplitRight:
					await SplitAsync(host, create, ask.Address, HerdrLayout.Right);
					break;
				case AskKind.SplitDown:
					await SplitAsync(host, create, ask.Address, HerdrLayout.Down);
					break;
				case AskKind.Move:
					await MoveAsync(host, create, ask.Address);
					break;
			}
		}
		catch (CoreRpcException ex) when (ex.Kind == "spawn_failed")
		{
			// Show herdr-app's launch-failure notice with the core's error message.
			Debug.WriteLine($"[Arrange] {ask.Kind}: {ex.Message}");
			await BusyRunner.Show("Terminal failed to start", ex.CoreMessage, host.CanInsert);
		}
		catch (CoreRpcException ex)
		{
			Debug.WriteLine($"[Arrange] {ask.Kind}: {ex.Message}");
			await BusyRunner.Show("Error", ex.CoreMessage, host.CanInsert);
		}
		catch (Exception ex)
		{
			Debug.WriteLine($"[Arrange] {ask.Kind} unexpected: {ex}");
			await BusyRunner.Show("Error", i18n.Translate("Something went wrong, please try again"), host.CanInsert);
		}
		finally
		{
			_busy = false;
		}
	}

	// Whether a space has a menu: every space (Close; New tab and the note for a pending one); the Mac's own group has none.
	public static bool HasSpaceMenu(AgentSpace space) => space.Id.Length > 0;

	// Offer Close pane only when connected and the pane has a close plan. The pane sheet and the menus share this check.
	public static bool CanClosePane(string address) => Create() is { } create && PaneClose(create, address) is not null;

	// A pane's close plan. One a space holds follows the desktop app's pane.close rules (the block's closability, the last
	// pane closing its tab or space). One no space holds (a sub-agent or another terminal started outside the layout) has
	// no pane on the machine, so it follows the desktop app's terminal.kill: the terminal and its sub-agent tree end.
	// Another machine's terminal (its address has a "/") is left alone, as in Move and in the list.
	private static ClosePlan? PaneClose(HerdrCreate create, string address) => SpaceOf(address) switch
	{
		{ Id.Length: > 0 } space => create.PlanClose(space.Id, null, address),
		{ } loose when !address.Contains('/', StringComparison.Ordinal) => new ClosePlan(CloseLevel.Pane, loose, null, [address], 0, 0),
		_ => null,
	};

	// A pane moves when its tree holds it (as for a split), or when it is in no space yet and a placed space can take it; a pane of
	// a pending tab waits. Another machine's terminal (its address has a "/") is never placed in this machine's layout.
	public static bool CanMove(string address) => address.Length > 0 && !address.Contains('/', StringComparison.Ordinal) && (CanSplit(address) || (Create() is not null && SpaceOf(address) is null or { Id.Length: 0 } && App.Herdr.Agents.Arranged.Exists(space => space is { Id.Length: > 0, Pending: false })));

	// Offer splits only when connected and the pane belongs to a placed space and tab, with its block under
	// a container in that tab's tree. Pending spaces or tabs and ungrouped terminals cannot split.
	public static bool CanSplit(string address)
	{
		if (Create() is null || SpaceOf(address) is not { Id.Length: > 0, Pending: false } space) { return false; }
		if (space.Tabs.Find(t => t.Terminals.Exists(terminal => terminal.Address == address)) is not { Root: { } root }) { return false; }
		return HerdrLayout.FindBlock(root, address) is { } block && HerdrLayout.Id(block) is { } id && HerdrLayout.Parent(root, id) is not null;
	}

	// Return a launch-failure message when a terminal started by this phone exits immediately with a nonzero code.
	// Other stream endings, or an unavailable lookup, return null.
	public static async Task<string?> LaunchFailureAsync(string address)
	{
		if (Create() is not { } create) { return null; }
		try
		{
			return await create.LaunchFailureAsync(address, CancellationToken.None);
		}
		catch (Exception ex)
		{
			Debug.WriteLine($"[Arrange] launch failure of {address}: {ex.Message}");
			return null;
		}
	}

	// Current space containing the terminal, or null if it is ungrouped.
	private static AgentSpace? SpaceOf(string address) => App.Herdr.Agents.Arranged.Find(space => space.Terminals.Exists(t => t.Address == address));

	// Tab label: explicit document name, then agent program name, then first terminal's program name or terminal name.
	internal static string TabName(AgentTab tab)
	{
		if (tab.Name.Length > 0) { return tab.Name; }
		AgentTerminal? agent = tab.Terminals.Find(t => t.App is not null);
		if (agent is not null && HerdrAgents.ProgramName(agent.App) is { Length: > 0 } program) { return program; }
		AgentTerminal first = tab.Terminals[0];
		return HerdrAgents.ProgramName(first.App) is { Length: > 0 } firstProgram ? firstProgram : first.Name;
	}

	// The program whose mark a tab shows (AgentTerminal.Mark): its agent's (a terminal that reports, as before), else the first terminal
	// whose program the programs table names, else null (the terminal glyph).
	internal static string? TabMark(AgentTab tab) => tab.Terminals.Find(t => t.App is not null)?.Mark ?? tab.Terminals.Find(t => t.Mark is not null)?.Mark;

	// The mark a tab or a terminal shows: its program's (AgentTerminal.Mark, TabMark), else the terminal glyph.
	internal static View Mark(string? app)
	{
		if (app is not null) { return PaneStrip.AgentMark(app, true); }
		Label glyph = new() { Style = App.Res<Style>("Lst.Glyph"), Text = "\uE94E" };
		AutomationProperties.SetIsInAccessibleTree(glyph, false);
		return glyph;
	}

	// New space offers folders already in use and Browse; selecting one starts the remote shell in a new space and tab, then opens it.
	private static async Task NewSpaceAsync(ArrangeHost host, HerdrCreate create)
	{
		ShellFacts facts = await create.FactsAsync(CancellationToken.None);
		string? folder = await ListSheet.PickFolderAsync(facts.Home, FoldersInUse(), dir => create.ListFoldersAsync(dir, CancellationToken.None), host.CanInsert);
		if (folder is null) { return; }
		string address = await create.RunAsync([], folder, true, HerdrCreate.NewId("sp"), HerdrCreate.NewId("tb"), host.Size, Pane.DisplayColors(), CancellationToken.None);
		await host.Open(address);
	}

	// Each document space's folder, then each live terminal's folder and cwd, without repeats, in that order.
	private static List<string> FoldersInUse()
	{
		HerdrAgents agents = App.Herdr.Agents;
		IEnumerable<string?> folders = HerdrLayout.Spaces(agents.LayoutDocument).Select(space => space["folder"]?.GetValue<string>())
			.Concat(agents.Arranged.SelectMany(space => space.Terminals).SelectMany(t => new[] { agents.FolderOf(t.Address), agents.CwdOf(t.Address) }));
		return [.. folders.OfType<string>().Where(folder => folder.Length > 0).Distinct()];
	}

	// Match herdr-app's new-menu order: Terminal, Start an agent (one row per installed agent), New space.
	// Show cached agents immediately; refresh the list when unknown or older than 60 seconds.
	private static async Task NewMenuAsync(ArrangeHost host, HerdrCreate create, string spaceId)
	{
		AgentSpace? space = App.Herdr.Agents.Arranged.Find(s => s.Id == spaceId);
		if (space is null || spaceId.Length == 0) { return; }
		List<string>? installed = create.Installed;
		MenuSheet? sheet = null;
		Task<MenuSheet.Row?> picked = MenuSheet.PopAsync(space.Name, NewEntries(installed, false), opened => sheet = opened, CanInsert: host.CanInsert);
		if (!create.InstalledFresh) { _ = RefreshAsync(); }
		MenuSheet.Row? row = await picked;
		if (row is null) { return; }
		if (row.Glyph == "\uE902")
		{
			await NewSpaceAsync(host, create);
			return;
		}
		IReadOnlyList<string> argv = row.Agent is { } key ? await create.AgentArgvAsync(HerdrAgents.Startable.First(agent => agent.Key == key).Run, CancellationToken.None) : [];
		await NewTabAsync(host, create, spaceId, argv);

		async Task RefreshAsync()
		{
			bool failed = false;
			try
			{
				installed = await create.CheckInstalledAsync(CancellationToken.None);
			}
			catch (Exception ex)
			{
				Debug.WriteLine($"[Arrange] installed agents: {ex.Message}");
				failed = true;
			}
			// A failed check keeps the last list (herdr-app shows the installed ones it knows); with none, its note.
			if (!picked.IsCompleted) { sheet?.Show(NewEntries(installed, failed)); }
		}
	}

	private static List<MenuSheet.Entry> NewEntries(List<string>? installed, bool failed)
	{
		List<MenuSheet.Entry> entries = [new MenuSheet.Row(i18n.Translate("Terminal"), Glyph: "\uE94E"), new MenuSheet.Section(i18n.Translate("Start an agent"))];
		if (installed is not null)
		{
			entries.AddRange(HerdrAgents.Startable.Where(agent => installed.Contains(agent.Run[0])).Select(agent => new MenuSheet.Row(agent.Name, Agent: agent.Key)));
		}
		else
		{
			entries.Add(new MenuSheet.Note(i18n.Translate(failed ? "Could not check installed agents" : "Checking installed agents…")));
		}
		entries.Add(new MenuSheet.Separator());
		entries.Add(new MenuSheet.Row(i18n.Translate("New space"), Glyph: "\uE902"));
		return entries;
	}

	// Start argv in a new tab (empty argv uses the core shell), then open it. Use the current pane's folder
	// when it belongs to this space; otherwise use the space's current folder.
	private static async Task NewTabAsync(ArrangeHost host, HerdrCreate create, string spaceId, IReadOnlyList<string> argv)
	{
		string? folder = host.Pane is { } pane && SpaceOf(pane)?.Id == spaceId ? App.Herdr.Agents.FolderOf(pane) : null;
		folder ??= await create.WhereSpaceIsAsync(spaceId, CancellationToken.None);
		string address = await create.RunAsync(argv, folder, false, spaceId, HerdrCreate.NewId("tb"), host.Size, Pane.DisplayColors(), CancellationToken.None);
		await host.Open(address);
	}

	// Pending spaces offer New tab and a waiting note; placed spaces offer Rename.
	// All spaces offer Close after herdr-app's separator.
	private static async Task SpaceMenuAsync(ArrangeHost host, HerdrCreate create, string spaceId)
	{
		if (App.Herdr.Agents.Arranged.Find(s => s.Id == spaceId) is not { } space || !HasSpaceMenu(space)) { return; }
		MenuSheet.Row rename = new(i18n.Translate("Rename"), Glyph: Pen);
		MenuSheet.Row newTab = new(i18n.Translate("New tab"), Glyph: "\uE902");
		MenuSheet.Row close = new(i18n.Translate("Close"), Glyph: "\uE91D", Need: true);
		List<MenuSheet.Entry> entries = space.Pending ? [newTab, new MenuSheet.Separator(), close, new MenuSheet.Note(i18n.Translate("Waiting for Herdr on the machine to place it."))] : [rename, new MenuSheet.Separator(), close];
		MenuSheet.Row? row = await MenuSheet.PopAsync(space.Name, entries, lead: AgentList.Tile(space.Name, space.Order), CanInsert: host.CanInsert);
		if (row == rename) { await RenameAsync(host, create, spaceId, null); }
		else if (row == newTab) { await NewTabAsync(host, create, spaceId, []); }
		else if (row == close && create.PlanClose(spaceId, null, null) is { } plan) { await CloseAsync(host, create, plan); }
	}

	// Tab menu matches herdr-app: Rename, New tab, separator, Close.
	// Pending tabs have no Root yet, so they show a waiting note instead of Rename.
	// A pane row's hold: its tab's menu, with Move this pane… for the row's pane (address); a terminal in no space gets that
	// and Close pane, each when it applies.
	private static async Task TabMenuAsync(ArrangeHost host, HerdrCreate create, string spaceId, string tabId, string address)
	{
		MenuSheet.Row move = new(i18n.Translate("Move this pane…"), Glyph: "\uE96D");
		if (App.Herdr.Agents.Arranged.Find(s => s.Id == spaceId)?.Tabs.Find(t => t.Id == tabId) is not { } tab)
		{
			if (spaceId.Length > 0 || App.Herdr.Agents.Terminals.GetValueOrDefault(address) is not { } loose) { return; }
			MenuSheet.Row closePane = ClosePaneRow();
			bool moves = CanMove(address), closes = CanClosePane(address);
			List<MenuSheet.Entry> looseEntries = [.. moves ? [move] : Array.Empty<MenuSheet.Entry>(), .. moves && closes ? [new MenuSheet.Separator()] : Array.Empty<MenuSheet.Entry>(), .. closes ? [closePane] : Array.Empty<MenuSheet.Entry>()];
			if (looseEntries.Count == 0) { return; }
			MenuSheet.Row? picked = await MenuSheet.PopAsync(PaneName(loose), looseEntries, lead: Mark(loose.Mark), subtitle: address, CanInsert: host.CanInsert);
			if (picked == move) { await MoveAsync(host, create, address); }
			else if (picked == closePane) { await ClosePaneAsync(host, create, address); }
			return;
		}
		MenuSheet.Row rename = new(i18n.Translate("Rename"), Glyph: Pen);
		MenuSheet.Row newTab = new(i18n.Translate("New tab"), Glyph: "\uE902");
		MenuSheet.Row close = new(i18n.Translate("Close"), Glyph: "\uE91D", Need: true);
		List<MenuSheet.Entry> entries = tab.Root is null ? [newTab, new MenuSheet.Separator(), close, new MenuSheet.Note(i18n.Translate("Waiting for Herdr on the machine to place it."))] : [rename, newTab, .. CanMove(address) ? [move] : Array.Empty<MenuSheet.Entry>(), new MenuSheet.Separator(), close];
		MenuSheet.Row? row = await MenuSheet.PopAsync(TabName(tab), entries, lead: Mark(TabMark(tab)), CanInsert: host.CanInsert);
		if (row == move) { await MoveAsync(host, create, address); }
		else if (row == rename) { await RenameAsync(host, create, spaceId, tabId); }
		else if (row == newTab) { await NewTabAsync(host, create, spaceId, []); }
		else if (row == close && create.PlanClose(spaceId, tabId, null) is { } plan) { await CloseAsync(host, create, plan); }
	}

	// Rename uses herdr-app's Lucide square-pen icon.
	private const string Pen = "\uE95D";

	// Rename a space (null tabId), a tab, or a pane (its address) in a FormSheet. Titles are "Rename space" / "Rename tab" /
	// "Rename pane"; the Name field selects the document's current name, or is empty for an automatic name. Hints explain the
	// folder / number / own-name fallbacks. Save trims text into spaces[i].name, tabs[j].name or the pane's block title (where
	// the desktop app's pane.rename keeps it) via EditDocumentAsync: read, edit in place, compare-and-set, at most three attempts.
	// Document events refresh the list. After three conflicts, keep the sheet open with "The layout changed on the machine.
	// Try again."; connection or core errors also keep it open with their message. If the space, tab or pane disappears,
	// write nothing and close the sheet. Cancel makes no change.
	private static async Task RenameAsync(ArrangeHost host, HerdrCreate create, string spaceId, string? tabId, string? pane = null)
	{
		if (Named(App.Herdr.Agents.LayoutDocument, spaceId, tabId, pane) is not { } named) { return; }
		string given = named.Node[named.Field] is JsonValue value && value.TryGetValue(out string? name) ? name : "";
		FormSheet.Form form = new(i18n.Translate(pane is not null ? "Rename pane" : tabId is null ? "Rename space" : "Rename tab"), i18n.Translate("Save"), SaveAsync, i18n.Translate("Name"), i18n.Translate(pane is not null ? "Empty: its own name" : tabId is null ? "Empty: named after its folder" : "Empty: its number"), given);
		// The keyboard comes up on the field once the sheet has slid up (FormSheet.Shown), the given name selected.
		await FormSheet.PopAsync(form, sheet => sheet.Shown += sheet.FocusField, host.CanInsert);

		async Task<FormSheet.Outcome> SaveAsync(string text)
		{
			string wanted = text.Trim();
			try
			{
				DocEdit edit = await create.EditDocumentAsync(document => SetName(document, spaceId, tabId, pane, wanted), CancellationToken.None);
				return edit == DocEdit.Conflicted ? new FormSheet.Outcome(i18n.Translate("The layout changed on the machine. Try again.")) : new FormSheet.Outcome(null, wanted);
			}
			catch (Exception ex)
			{
				Debug.WriteLine($"[Arrange] rename {spaceId} {tabId}: {ex.Message}");
				return new FormSheet.Outcome(Problem(ex));
			}
		}
	}

	// What a rename writes: the space (tabId null) or the tab and its "name", or the pane's block and its "title"; null when
	// it is gone.
	private static (JsonObject Node, string Field)? Named(JsonNode? document, string spaceId, string? tabId, string? pane)
	{
		if (pane is not null) { return HerdrLayout.FindTabOf(document, pane) is { Tab: var held } && held["root"] is JsonObject root && HerdrLayout.FindBlock(root, pane) is { } block ? (block, "title") : null; }
		JsonObject? space = HerdrLayout.Spaces(document).FirstOrDefault(s => HerdrLayout.Id(s) == spaceId);
		JsonObject? target = tabId is null ? space : space is null ? null : HerdrLayout.Tabs(space).FirstOrDefault(t => HerdrLayout.Id(t) == tabId);
		return target is null ? null : (target, "name");
	}

	// Sets that name in the freshly read document; false (nothing to write) when it is gone or already has that name. An
	// unnamed pane has no title at all, as before the desktop app's first pane.rename.
	private static bool SetName(JsonNode? document, string spaceId, string? tabId, string? pane, string name)
	{
		if (Named(document, spaceId, tabId, pane) is not { } named) { return false; }
		string now = named.Node[named.Field] is JsonValue value && value.TryGetValue(out string? held) ? held : "";
		if (pane is not null && name.Length == 0) { return named.Node.Remove(named.Field); }
		if (now == name && named.Node.ContainsKey(named.Field)) { return false; }
		named.Node[named.Field] = name;
		return true;
	}

	// Match herdr-app's pane.split: start the core shell in the pane's folder, falling back to the space's current
	// folder, or home if a followed folder has disappeared. Preserve space and tab labels. HerdrLayout.SplitAfter
	// validates the tree and idempotently places the terminal after the pane on the chosen axis, removing any prior
	// automatic adoption at the tab's right edge. Compare-and-set retries at most three times. On success, open
	// the new pane, which herdr-app also focuses. If creation succeeds but the edit fails (pane gone, validation,
	// conflicts, or disconnect), keep the terminal where herdr-app adopts it and show the error; never kill it.
	private static async Task SplitAsync(ArrangeHost host, HerdrCreate create, string pane, string axis)
	{
		if (!CanSplit(pane) || SpaceOf(pane) is not { } space || space.Tabs.Find(t => t.Terminals.Exists(x => x.Address == pane)) is not { } tab) { return; }
		string folder = App.Herdr.Agents.FolderOf(pane) is { Length: > 0 } own ? own : await create.WhereSpaceIsAsync(space.Id, CancellationToken.None);
		string terminal = await create.RunAsync([], folder, false, space.Id, tab.Id, host.Size, Pane.DisplayColors(), CancellationToken.None);
		DocEdit edit = await create.EditDocumentAsync(document =>
			HerdrLayout.SplitAfter(document, pane, terminal, axis, HerdrCreate.NewId("p"), HerdrCreate.NewId("s")) == LayoutSplit.Done, CancellationToken.None);
		if (edit == DocEdit.Written)
		{
			await host.Open(terminal);
			return;
		}
		Debug.WriteLine($"[Arrange] split {axis} of {pane} with {terminal}: {edit}");
		await BusyRunner.Show("Error", i18n.Translate(edit == DocEdit.Conflicted ? "The layout changed on the machine. Try again." : "Something went wrong, please try again"), host.CanInsert);
	}

	// Move a pane with its whole tree (its descendants, wherever they sit) within its machine: choose a space (its own first),
	// then New tab, a pane to sit to the right of or below, or No space. The programs keep running; only their place changes. A
	// move that would close a space asks first, as Close space does. One compare-and-set edit rewrites the layout (HerdrLayout.Move);
	// the layout decides the place, so the labels follow it only after the write (and go before it for No space, so the machine
	// never adopts the pane back). No space also stops keeping the terminals, as the machine does when it takes a pane away.
	private static async Task MoveAsync(ArrangeHost host, HerdrCreate create, string address)
	{
		if (!CanMove(address) || App.Herdr.Agents.Terminals.GetValueOrDefault(address) is not { } pane || App.Herdr.Api is not { } api) { return; }
		HerdrAgents agents = App.Herdr.Agents;
		List<string> tree = Tree(address);
		HashSet<string> members = [.. tree];
		AgentSpace? own = SpaceOf(address);
		List<AgentSpace> spaces = [.. agents.Arranged.Where(space => space is { Id.Length: > 0, Pending: false })];
		// Spaces can share a name: a repeated one gets the first free number after it, so every name in the picker is unique.
		List<string> names = [];
		foreach (AgentSpace each in spaces)
		{
			string name = each.Name;
			for (int n = 2; names.Contains(name); n++) { name = $"{each.Name} ({n})"; }
			names.Add(name);
		}
		AgentSpace? space = own is { Id.Length: > 0, Pending: false } ? own : null;
		MoveSheet.Pick? pick = null;
		string axis = HerdrLayout.Right;
		while (pick is null or { Act: MoveSheet.Act.OtherSpace })
		{
			if (space is null || pick is { Act: MoveSheet.Act.OtherSpace })
			{
				string? name = await PopupsHandle.PopListPickerAsync(names, i18n.Translate("Move to space"), space is null ? null : names[spaces.IndexOf(space)], host.CanInsert);
				// Cancel goes back to the sheet it came from, or ends the move when no sheet was open yet.
				if (name is null || names.IndexOf(name) < 0)
				{
					if (space is null) { return; }
					pick = null;
				}
				else { space = spaces[names.IndexOf(name)]; }
			}
			JsonObject? held = HerdrLayout.Spaces(agents.LayoutDocument).FirstOrDefault(s => HerdrLayout.Id(s) == space.Id);
			// New tab is offered unless every pane of the pane's own tab in this space belongs to the tree (it would only recreate it).
			bool alone = own?.Id == space.Id && own.Tabs.Find(tab => tab.Terminals.Exists(t => t.Address == address))?.Root is { } root && HerdrLayout.Walk(root).Where(node => HerdrLayout.Type(node) == "block").All(node => HerdrLayout.Terminal(node) is { } t && (members.Contains(t) || !agents.Terminals.ContainsKey(t)));
			pick = await MoveSheet.PopAsync(space, held, pane, members, !alone, own is { Id.Length: > 0 }, spaces.Count > 1, host.CanInsert);
			if (pick is null) { return; }
			if (pick.Act == MoveSheet.Act.Beside)
			{
				// Cancel on the side goes back to the sheet.
				MenuSheet.Row right = new(i18n.Translate("To the right"), Glyph: "\uE960"), below = new(i18n.Translate("Below"), Glyph: "\uE961");
				MenuSheet.Row? side = await MenuSheet.PopAsync(string.Format(i18n.Translate("Move «{0}»"), PaneName(pane)), [right, below], CanInsert: host.CanInsert);
				axis = side == below ? HerdrLayout.Down : HerdrLayout.Right;
				if (side is null) { pick = null; }
			}
		}
		if (space is null) { return; }
		await MoveToAsync(host, create, api, pane, pick.Act switch
		{
			MoveSheet.Act.NoSpace => new LayoutMove(tree, MoveTo.NoSpace),
			MoveSheet.Act.Beside => new LayoutMove(tree, MoveTo.Beside, space.Id, "", pick.Value, axis),
			_ => new LayoutMove(tree, MoveTo.NewTab, space.Id, HerdrCreate.NewId("tb")),
		});
	}

	// Send a kept sub-agent back under its parent, as the desktop app's terminal.park ("Send back"): its pane goes and it keeps
	// running. It is Move's No space for a pane that has a parent.
	private static async Task SendBackAsync(ArrangeHost host, HerdrCreate create, string address)
	{
		if (!CanSendBack(address) || App.Herdr.Agents.Terminals.GetValueOrDefault(address) is not { } pane || App.Herdr.Api is not { } api) { return; }
		await MoveToAsync(host, create, api, pane, new LayoutMove(Tree(address), MoveTo.NoSpace));
	}

	// Send back is offered for a pane the layout holds whose parent is live.
	private static bool CanSendBack(string address) => CanSplit(address) && App.Herdr.Agents.Terminals.GetValueOrDefault(address)?.Parent is { } parent && App.Herdr.Agents.Terminals.ContainsKey(parent);

	// Carry out a move of a pane with its tree (move.Tree, the pane first).
	private static async Task MoveToAsync(ArrangeHost host, HerdrCreate create, CoreApi api, AgentTerminal pane, LayoutMove move)
	{
		HerdrAgents agents = App.Herdr.Agents;
		string address = pane.Address;
		IReadOnlyList<string> tree = move.Tree;
		// The same move on a copy of the layout tells what it would do: a target gone, or spaces it would close.
		JsonNode? trial = agents.LayoutDocument?.DeepClone();
		LayoutSplit planned = HerdrLayout.Move(trial, move, agents.Terminals.ContainsKey, HerdrCreate.NewId);
		if (planned != LayoutSplit.Done)
		{
			// A space gone meanwhile is a layout that changed, not a pane that is gone.
			bool spaceGone = move.To != MoveTo.NoSpace && !HerdrLayout.Spaces(agents.LayoutDocument).Any(s => HerdrLayout.Id(s) == move.SpaceId);
			await MoveFailedAsync(host, address, spaceGone ? null : planned);
			return;
		}
		HashSet<string> confirmed = Closed(agents.LayoutDocument, trial);
		List<string> closing = [.. confirmed.Select(id => agents.Arranged.Find(a => a.Id == id)?.Name ?? id)];
		if (closing.Count > 0)
		{
			string confirm = i18n.Translate("Confirm");
			string text = string.Format(CultureInfo.CurrentCulture, i18n.Translate("Moving «{0}» closes the space «{1}»."), PaneName(pane), string.Join(", ", closing));
			if (await PopupsHandle.PopDisplayAsync(i18n.Translate("Close space?"), text, [confirm, i18n.Translate("Cancel")], CanInsert: host.CanInsert) != confirm) { return; }
		}
		if (move.To == MoveTo.NoSpace)
		{
			foreach (string member in tree)
			{
				await api.LabelAsync(member, "herdr.space", "", CancellationToken.None);
				await api.LabelAsync(member, "herdr.tab", "", CancellationToken.None);
			}
		}
		LayoutSplit result = LayoutSplit.Refused;
		JsonNode? written = null;
		bool unasked = false;
		DocEdit edit = await create.EditDocumentAsync(document =>
		{
			// A retry runs on a newer layout: a space it would close that was not confirmed stops the move, as a changed layout.
			JsonNode? before = document?.DeepClone();
			result = HerdrLayout.Move(document, move, agents.Terminals.ContainsKey, HerdrCreate.NewId);
			written = document;
			unasked = result == LayoutSplit.Done && !Closed(before, document).IsSubsetOf(confirmed);
			return result == LayoutSplit.Done && !unasked;
		}, CancellationToken.None);
		if (edit != DocEdit.Written)
		{
			await MoveFailedAsync(host, address, edit == DocEdit.Conflicted || unasked ? null : result);
			return;
		}
		foreach (string member in tree)
		{
			if (move.To == MoveTo.NoSpace)
			{
				await api.KeepAsync(member, false, CancellationToken.None);
			}
			else if (HerdrLayout.FindTabOf(written, member) is { } placed)
			{
				await api.LabelAsync(member, "herdr.space", HerdrLayout.Id(placed.Space) ?? "", CancellationToken.None);
				await api.LabelAsync(member, "herdr.tab", HerdrLayout.Id(placed.Tab) ?? "", CancellationToken.None);
			}
		}
	}

	// The ids of the spaces in before that are no longer in after.
	private static HashSet<string> Closed(JsonNode? before, JsonNode? after) =>
		[.. HerdrLayout.Spaces(before).Select(HerdrLayout.Id).OfType<string>().Except(HerdrLayout.Spaces(after).Select(HerdrLayout.Id).OfType<string>())];

	// The pane and its live descendants on this machine, the pane first (the layout keeps the others in its own order).
	private static List<string> Tree(string address)
	{
		List<AgentTerminal> live = [.. App.Herdr.Agents.Terminals.Values.Where(t => !t.Address.Contains('/', StringComparison.Ordinal))];
		List<string> tree = [address];
		for (int i = 0; i < tree.Count; i++)
		{
			string parent = tree[i];
			tree.AddRange(live.Where(t => t.Parent == parent && !tree.Contains(t.Address)).Select(t => t.Address).ToList());
		}
		return tree;
	}

	// A move that could not be written: the target pane is gone (Missing), the layout kept changing (null), or something else.
	private static Task MoveFailedAsync(ArrangeHost host, string address, LayoutSplit? result)
	{
		Debug.WriteLine($"[Arrange] move {address}: {result?.ToString() ?? "conflicted"}");
		string text = result switch
		{
			null => "The layout changed on the machine. Try again.",
			LayoutSplit.Missing => "That pane is gone.",
			_ => "Something went wrong, please try again",
		};
		return BusyRunner.Show("Error", i18n.Translate(text), host.CanInsert);
	}

	// Compute the full kill set, including all descendant agents. Confirm a space with "Close space?" and
	// "<name> — n tabs, m terminals"; for a pane or tab, list each working or blocked terminal before confirmation.
	// The host leaves affected panes first, selecting the nearest survivor or returning to the list.
	// Await kills one at a time; stop on the first failure without undoing completed kills.
	private static async Task CloseAsync(ArrangeHost host, HerdrCreate create, ClosePlan plan)
	{
		List<string> kill = create.KillSet(plan.Terminals);
		List<string> lines = WorkingLines(kill);
		if (plan.Level == CloseLevel.Space || lines.Count > 0)
		{
			string title = i18n.Translate(plan.Level switch { CloseLevel.Space => "Close space?", CloseLevel.Tab => "Close tab?", _ => "Close pane?" });
			if (plan.Level == CloseLevel.Space)
			{
				lines.Insert(0, string.Format(CultureInfo.CurrentCulture, i18n.Translate("{0} — {1}, {2}"), plan.Space.Name,
					Count(plan.Tabs, "1 tab", "{0} tabs"), Count(plan.Panes, "1 terminal", "{0} terminals")));
			}
			string confirm = i18n.Translate("Confirm");
			if (await PopupsHandle.PopDisplayAsync(title, string.Join("\n", lines), [confirm, i18n.Translate("Cancel")], CanInsert: host.CanInsert) != confirm) { return; }
			// What runs may have changed while the question was open (a sub-agent started): the set again, from the same terminals.
			kill = create.KillSet(plan.Terminals);
		}
		await KillAllAsync(host, kill);
	}

	// Confirmation lists each working or blocked terminal in the kill set by program name, falling back to terminal name.
	private static List<string> WorkingLines(IEnumerable<string> kill)
	{
		HerdrAgents agents = App.Herdr.Agents;
		return [.. kill.Select(address => agents.Terminals.GetValueOrDefault(address)).OfType<AgentTerminal>()
			.Where(t => t.Word is "working" or "blocked")
			.Select(t => string.Format(CultureInfo.CurrentCulture, i18n.Translate(t.Word == "working" ? "{0} is working." : "{0} needs you"),
				HerdrAgents.ProgramName(t.App) ?? t.Name))];
	}

	// Check the connection before moving the host or killing anything; a disconnected close reports "Connection lost".
	// Then leave affected panes and await each kill in order. A failed kill throws and stops the sequence.
	private static async Task KillAllAsync(ArrangeHost host, List<string> kill)
	{
		if (App.Herdr.State != SessionState.Connected || App.Herdr.Api is not { } api)
		{
			await BusyRunner.Show("Error", i18n.Translate("Connection lost"), host.CanInsert);
			return;
		}
		if (host.Closing is { } closing) { await closing(kill); }
		foreach (string address in kill) { await api.KillAsync(address, CancellationToken.None); }
	}

	// Close pane from the sheet or a menu, by the pane's close plan.
	private static async Task ClosePaneAsync(ArrangeHost host, HerdrCreate create, string address)
	{
		if (PaneClose(create, address) is { } plan) { await CloseAsync(host, create, plan); }
	}

	// What a failed step shows: the core's message, "Connection lost" when the line dropped, else the generic error.
	private static string Problem(Exception ex) => ex switch
	{
		CoreRpcException rpc => rpc.CoreMessage,
		CoreLostException => i18n.Translate("Connection lost"),
		_ when App.Herdr.State != SessionState.Connected => i18n.Translate("Connection lost"),
		_ => i18n.Translate("Something went wrong, please try again"),
	};

	// Format counts with the appropriate singular or plural translation.
	private static string Count(int n, string one, string many) =>
		n == 1 ? i18n.Translate(one) : string.Format(CultureInfo.CurrentCulture, i18n.Translate(many), n);

	// A pane's shown name (the pane sheet's head, its map's pieces, the pane menu's title): the name someone gave it, else its
	// agent's program name, else the terminal's name, as the desktop app's pane header.
	internal static string PaneName(AgentTerminal terminal) => terminal.Given ?? (HerdrAgents.ProgramName(terminal.App) is { Length: > 0 } program ? program : terminal.Name);

	// The remote home for paths shown with "~"; a failed lookup leaves the full path visible.
	internal static async Task<string?> HomeAsync()
	{
		if (Create() is not { } create) { return null; }
		try { return (await create.FactsAsync(CancellationToken.None)).Home; }
		catch (Exception ex)
		{
			Debug.WriteLine($"[Arrange] home: {ex.Message}");
			return null;
		}
	}

	// Pane menu, in the desktop app's order with the phone's own rows between: Rename (a pane the layout holds); Split right, Split
	// down (CanSplit); Move; Find in terminal; Pin / Unpin (agents only); Read aloud or Stop reading; Send back to its parent
	// (CanSendBack); separator; Close pane (CanClosePane). The desktop app's Zoom and right-click routing belong to the Mac's own
	// screen and mouse, so they are not here.
	// A terminal no space holds has no splits. Read invokes the page's existing read-key action.
	private static async Task PaneMenuAsync(ArrangeHost host, HerdrCreate create, string address)
	{
		if (App.Herdr.Agents.Terminals.GetValueOrDefault(address) is not { } pane) { return; }
		bool reading = host.Reading?.Invoke() ?? false;
		MenuSheet.Row find = new(i18n.Translate("Find in terminal"), Glyph: "");
		MenuSheet.Row pin = new(i18n.Translate(pane.Pinned ? "Unpin" : "Pin"), Glyph: "");
		MenuSheet.Row read = new(i18n.Translate(reading ? "Stop reading" : "Read aloud"), Glyph: reading ? "" : "");
		MenuSheet.Row close = ClosePaneRow();
		MenuSheet.Row splitRight = new(i18n.Translate("Split right"), Glyph: "");
		MenuSheet.Row splitDown = new(i18n.Translate("Split down"), Glyph: "");
		MenuSheet.Row move = new(i18n.Translate("Move"), Glyph: "");
		MenuSheet.Row rename = new(i18n.Translate("Rename"), Glyph: Pen);
		MenuSheet.Row back = new(string.Format(CultureInfo.CurrentCulture, i18n.Translate("Send back to {0}"), pane.Parent is { } parent && App.Herdr.Agents.Terminals.GetValueOrDefault(parent) is { } owner ? PaneName(owner) : ""), Glyph: "\uE96D");
		bool held = HerdrLayout.FindTabOf(App.Herdr.Agents.LayoutDocument, address) is not null;
		List<MenuSheet.Entry> entries = [.. held ? [rename] : Array.Empty<MenuSheet.Entry>(), .. CanSplit(address) ? [splitRight, splitDown] : Array.Empty<MenuSheet.Entry>(), .. CanMove(address) ? [move] : Array.Empty<MenuSheet.Entry>(), find];
		if (pane.Word is not null) { entries.Add(pin); }
		entries.Add(read);
		if (CanSendBack(address)) { entries.Add(back); }
		if (CanClosePane(address)) { entries.AddRange([new MenuSheet.Separator(), close]); }
		string? home = null;
		try { home = (await create.FactsAsync(CancellationToken.None)).Home; }
		catch (Exception ex) { Debug.WriteLine($"[Arrange] pane menu home: {ex.Message}"); }
		string subtitle = App.Herdr.Agents.FolderOf(address) is { Length: > 0 } folder ? $"{address} · {(home is null ? folder : RemotePath.Tilde(folder, home, RemotePath.IsWindows(home)))}" : address;
		MenuSheet.Row? row = await MenuSheet.PopAsync(PaneName(pane), entries, lead: Mark(pane.Mark), subtitle: subtitle, CanInsert: host.CanInsert);
		if (row == move) { await MoveAsync(host, create, address); }
		else if (row == rename) { await RenameAsync(host, create, "", null, address); }
		else if (row == back) { await SendBackAsync(host, create, address); }
		else if (row == splitRight) { await SplitAsync(host, create, address, HerdrLayout.Right); }
		else if (row == splitDown) { await SplitAsync(host, create, address, HerdrLayout.Down); }
		else if (row == find) { host.Find?.Invoke(); }
		else if (row == read) { host.Read?.Invoke(); }
		else if (row == pin && App.Herdr.Api is { } api) { await api.LabelAsync(address, "herdr.pinned", pane.Pinned ? "" : "1", CancellationToken.None); }
		else if (row == close) { await ClosePaneAsync(host, create, address); }
	}

	// The menus' Close pane row.
	private static MenuSheet.Row ClosePaneRow() => new(i18n.Translate("Close pane"), Glyph: "\uE91D", Need: true);

	// An agent row's hold: Pin or Unpin (its pinned label set to "1" or removed; label events refresh the list), then Close pane
	// when the pane has a close plan.
	private static async Task AgentMenuAsync(ArrangeHost host, HerdrCreate create, string address)
	{
		if (App.Herdr.Agents.Terminals.GetValueOrDefault(address) is not { } agent) { return; }
		string title = agent.Space.Length > 0 ? agent.Space : agent.Title;
		string subtitle = agent.Word is { } word ? $"{address} · {PaneStrip.StatusText(word)}" : address;
		MenuSheet.Row pin = new(i18n.Translate(agent.Pinned ? "Unpin" : "Pin"), Glyph: "\uE95F");
		MenuSheet.Row close = ClosePaneRow();
		MenuSheet.Row? row = await MenuSheet.PopAsync(title, [pin, .. CanClosePane(address) ? [new MenuSheet.Separator(), close] : Array.Empty<MenuSheet.Entry>()], lead: Mark(agent.Mark), subtitle: subtitle, CanInsert: host.CanInsert);
		if (row == pin && App.Herdr.Api is { } api) { await api.LabelAsync(address, "herdr.pinned", agent.Pinned ? "" : "1", CancellationToken.None); }
		else if (row == close) { await ClosePaneAsync(host, create, address); }
	}
}
