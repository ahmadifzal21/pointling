using System.Diagnostics;
using System.Windows;
using Clicky.Windows.Companion;

namespace Clicky.Windows.Automation;

internal static class ControlReferenceResolver
{
    public static bool HasReference(ProgramCall call) => call.Arguments
        .OfType<Dictionary<string, object?>>()
        .Any(argument => argument.Keys.Any(IsReferenceKey));

    public static bool TryResolve(ProgramCall call, UiaOutlineSnapshot? outline, out Rect bounds)
    {
        bounds = Rect.Empty;
        Dictionary<string, object?>[] referenceArguments = call.Arguments
            .OfType<Dictionary<string, object?>>()
            .Where(argument => argument.Keys.Any(IsReferenceKey))
            .ToArray();
        if (referenceArguments.Length != 1 || referenceArguments[0].Count != 1
            || referenceArguments[0].Single().Key != "ref"
            || referenceArguments[0].Single().Value is not string reference || string.IsNullOrWhiteSpace(reference))
        {
            Trace.WriteLine("Control reference skipped: invalid or duplicate ref argument.");
            return false;
        }
        if (outline is null || !outline.BoundsByRef.TryGetValue(reference, out Rect controlBounds))
        {
            Trace.WriteLine($"Control reference {reference} skipped: unknown or stale in this turn.");
            return false;
        }
        if (controlBounds.IsEmpty || controlBounds.Width <= 0 || controlBounds.Height <= 0
            || !double.IsFinite(controlBounds.X) || !double.IsFinite(controlBounds.Y)
            || !double.IsFinite(controlBounds.Width) || !double.IsFinite(controlBounds.Height)
            || !double.IsFinite(controlBounds.Right) || !double.IsFinite(controlBounds.Bottom))
        {
            Trace.WriteLine($"Control reference {reference} skipped: invalid control bounds.");
            return false;
        }
        bounds = controlBounds;
        return true;
    }

    private static bool IsReferenceKey(string key) => string.Equals(key, "ref", StringComparison.OrdinalIgnoreCase);
}
