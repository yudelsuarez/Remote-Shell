using Android.App;
using Android.Content;
using Android.OS;
using HerdrRemote.Services;

namespace HerdrRemote;

// A cold tap starts here, so use the launcher splash and let the launcher take over the task's identity.
[Activity(Exported = false, Theme = "@style/Maui.SplashTheme", RelinquishTaskIdentity = true, AutoRemoveFromRecents = true)]
public sealed class NotificationActivity : Activity
{
	internal const string AgentAction = "herdr.agent.open-pane";
	internal const string ReaderAction = "herdr.reading.controls";

	internal abstract record Route
	{
		internal sealed record Reader : Route;
		internal sealed record Pane(string PaneId, string Machine) : Route;
	}

	// Both activities access this slot only on the Android UI thread.
	private static Route? _pendingRoute;

	internal static Route? TakeRoute()
	{
		Route? route = _pendingRoute;
		_pendingRoute = null;
		return route;
	}

	protected override void OnCreate(Bundle? savedInstanceState)
	{
		base.OnCreate(savedInstanceState);
		try
		{
			if (savedInstanceState is not null || Intent is not { Data: null } intent) { return; }
			// Reopening the task from Recents replays the original tap; open the app without repeating the old route.
			bool fromHistory = intent.Flags.HasFlag(ActivityFlags.LaunchedFromHistory);
			using Bundle? extras = intent.Extras;
			Route? route = fromHistory ? null : intent.Action switch
			{
				ReaderAction when extras is null or { IsEmpty: true } => new Route.Reader(),
				AgentAction when extras is not null && extras.Size() == 2 && extras.GetString(AgentNotifier.PaneExtra) is { } pane && !string.IsNullOrWhiteSpace(pane) && extras.GetString(AgentNotifier.MachineExtra) is { } machine && !string.IsNullOrWhiteSpace(machine) => new Route.Pane(pane, machine),
				_ => null
			};
			if (route is null && !fromHistory) { return; }

			using var launch = new Intent(this, typeof(MainActivity));
			launch.SetAction(Android.Content.Intent.ActionMain);
			launch.AddCategory(Android.Content.Intent.CategoryLauncher);
			launch.AddFlags(ActivityFlags.NewTask);
			_pendingRoute = route;
			StartActivity(launch);
		}
		catch (Exception ex) when (ex is ActivityNotFoundException or Java.Lang.SecurityException)
		{
			_pendingRoute = null;
			System.Diagnostics.Debug.WriteLine($"[NotificationActivity] launcher failed: {ex.GetType().Name}");
		}
		finally { Finish(); }
	}
}
