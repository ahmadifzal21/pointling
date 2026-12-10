using System.Runtime.InteropServices;
using System.Windows.Forms;
using Clicky.Windows.Display;

namespace Clicky.Windows.Guide;

/// <summary>
/// The tray's right-click menu as the guide drives it: opened at the tray icon for a step that points at one of its items, the
/// item's place on screen while it is open, and closed again when the guide moves on (only if the guide opened it).
/// </summary>
internal sealed class GuideTrayMenu(Func<ContextMenuStrip?> menu)
{
    private ContextMenuStrip? openedByGuide;

    /// <summary>
    /// Opens the menu above and left of <paramref name="anchor"/> (physical pixels). The menu is made foreground first, as
    /// NotifyIcon does, so a click elsewhere closes it; Windows may refuse that, which is why the card also has "Show me".
    /// </summary>
    public void Open(System.Drawing.Point anchor)
    {
        if (menu() is not { } strip) return;
        SetForegroundWindow(strip.Handle);
        strip.Show(anchor, ToolStripDropDownDirection.AboveLeft);
        openedByGuide = strip;
    }

    /// <summary>Where the shown item with this text is, in physical pixels; null while the menu is closed or has no such item.</summary>
    public PixelRect? ItemBounds(string text)
    {
        if (menu() is not { Visible: true } strip
            || strip.Items.OfType<ToolStripItem>().FirstOrDefault(item => item.Visible && item.Text == text) is not { } found) return null;
        System.Drawing.Rectangle bounds = strip.RectangleToScreen(found.Bounds);
        return new PixelRect(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
    }

    public void Close()
    {
        openedByGuide?.Close();
        openedByGuide = null;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr handle);
}
