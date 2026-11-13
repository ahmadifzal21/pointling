using Clicky.Windows.Input;

namespace Clicky.Windows.Tests;

public sealed class TextInsertionTests
{
    [Theory]
    [InlineData("ConsoleWindowClass", true)]
    [InlineData("CASCADIA_HOSTING_WINDOW_CLASS", true)]
    [InlineData("Notepad", false)]
    [InlineData("Chrome_WidgetWin_1", false)]
    public void Terminals_PasteWithShiftInsert(string windowClassName, bool shiftInsert) =>
        Assert.Equal(shiftInsert ? TextInsertion.PasteKey.ShiftInsert : TextInsertion.PasteKey.ControlV, TextInsertion.PasteKeyFor(windowClassName));

    // InsertAsync itself is proven end to end in the real app (verify-clicky-windows): a unit test would overwrite the clipboard of
    // whoever runs the tests.
}
