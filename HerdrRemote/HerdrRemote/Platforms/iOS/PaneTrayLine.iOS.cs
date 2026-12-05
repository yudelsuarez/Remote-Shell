using UIKit;

namespace HerdrRemote.Pages;

public partial class Pane
{
	private static partial int TrayLineOffset(InputView target, int offset, bool down)
	{
		if (target.Handler?.PlatformView is not IUITextInput text) { return offset; }
		UITextPosition start = text.BeginningOfDocument;
		if (text.GetPosition(start, offset) is not { } caret) { return offset; }
		UITextLayoutDirection direction = down ? UITextLayoutDirection.Down : UITextLayoutDirection.Up;
		return text.GetPosition(caret, direction, 1) is { } next ? (int)text.GetOffsetFromPosition(start, next) : offset;
	}
}
