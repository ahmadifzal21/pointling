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

    [Fact]
    public void TypingFallback_SendsEachCharacterAsUnicode_AndLineBreaksAsShiftEnter()
    {
        TextInsertion.KeyboardInput[] keys = TextInsertion.TypingKeys("a\r\n😀");

        // "a" down/up, Shift+Enter (4 events), then the emoji's two UTF-16 units, each down/up.
        Assert.Equal(10, keys.Length);
        Assert.Equal(('a', TextInsertion.KEYEVENTF_UNICODE), ((char)keys[0].ScanCode, keys[0].Flags));
        Assert.Equal(0, keys[0].VirtualKey);
        Assert.Equal(TextInsertion.VK_RETURN, keys[3].VirtualKey);
        Assert.Equal("😀", new string([(char)keys[6].ScanCode, (char)keys[8].ScanCode]));
        Assert.All(keys[6..], key => Assert.NotEqual(0u, key.Flags & TextInsertion.KEYEVENTF_UNICODE));
    }

    // InsertAsync itself is proven end to end in the real app (verify-clicky-windows): a unit test would overwrite the clipboard of
    // whoever runs the tests.
}
