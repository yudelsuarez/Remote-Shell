namespace HerdrRemote.Pages;

// Only the leaf uses the window context; Shell's disposable wrappers keep their own fragment context.
public sealed class TerminalHost : ContentView
{
	internal IMauiContext? RetainedContext { get; private set; }
	private object? _mapping;
	private Func<bool>? _attached;
	private Action? _detach;
	private bool _arranged;
	private TaskCompletionSource? _detaching;
	internal bool IsAttached => _attached?.Invoke() == true;
	internal bool IsLayoutReady => _arranged && IsAttached;
	internal event Action? Changed;

	internal void Bind(IMauiContext context)
	{
		if (RetainedContext is not null && RetainedContext != context) { throw new InvalidOperationException("The terminal belongs to another window context."); }
		RetainedContext = context;
	}

	internal void Map(object mapping, Func<bool> attached, Action detach)
	{
		_mapping = mapping;
		_attached = attached;
		_detach = detach;
		RequireArrangement();
	}

	internal void NativeChanged(object mapping, bool arranged = false)
	{
		if (_mapping != mapping) { return; }
		if (!IsAttached)
		{
			_arranged = false;
			_detaching?.TrySetResult();
			_detaching = null;
		}
		else if (arranged) { _arranged = true; }
		Changed?.Invoke();
	}

	internal void Unmap(object mapping)
	{
		if (_mapping != mapping) { return; }
		_mapping = null;
		_attached = null;
		_detach = null;
		_arranged = false;
		_detaching?.TrySetResult();
		_detaching = null;
		Changed?.Invoke();
	}

	internal void RequireArrangement()
	{
		_arranged = false;
		InvalidateMeasure();
		Changed?.Invoke();
	}

	internal Task WaitForDetachAsync()
	{
		if (!IsAttached) { return Task.CompletedTask; }
		_detaching ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
		return _detaching.Task;
	}

	internal void Detach() => _detach?.Invoke();
	internal void ClearContext()
	{
		try { Detach(); }
		finally
		{
			RetainedContext = null;
			if (_mapping is { } mapping) { Unmap(mapping); }
		}
	}
}

// The visible, keyboard-safe window and the retained terminal's logical size are independent.
public sealed class TerminalViewport : Layout
{
	internal Func<double, double>? CanvasHeight { get; set; }
	internal event Action<double>? Arranged;

	protected override Microsoft.Maui.Layouts.ILayoutManager CreateLayoutManager() => new Manager(this);

	private sealed class Manager(TerminalViewport viewport) : Microsoft.Maui.Layouts.ILayoutManager
	{
		public Size Measure(double widthConstraint, double heightConstraint)
		{
			double width = double.IsFinite(widthConstraint) ? widthConstraint : 0;
			double height = double.IsFinite(heightConstraint) ? heightConstraint : 0;
			double full = Math.Max(0, viewport.CanvasHeight?.Invoke(width) ?? 0);
			foreach (IView child in viewport) { child.Measure(width, full); }
			return new Size(width, height);
		}

		public Size ArrangeChildren(Rect bounds)
		{
			double full = Math.Max(0, viewport.CanvasHeight?.Invoke(bounds.Width) ?? 0);
			if (full <= 0) { return bounds.Size; }
			foreach (IView child in viewport) { child.Arrange(new Rect(0, 0, bounds.Width, full)); }
			viewport.Arranged?.Invoke(Math.Min(bounds.Height, full));
			return bounds.Size;
		}
	}
}
