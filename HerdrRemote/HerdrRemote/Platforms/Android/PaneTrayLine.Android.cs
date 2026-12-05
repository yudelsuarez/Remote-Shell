using Android.Widget;

namespace HerdrRemote.Pages;

public partial class Pane
{
	private static partial int TrayLineOffset(InputView target, int offset, bool down)
	{
		if (target.Handler?.PlatformView is not EditText { Layout: { } layout }) { return offset; }
		int line = layout.GetLineForOffset(offset) + (down ? 1 : -1);
		return line >= 0 && line < layout.LineCount ? layout.GetOffsetForHorizontal(line, layout.GetPrimaryHorizontal(offset)) : offset;
	}
}
