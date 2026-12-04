using System.Diagnostics.CodeAnalysis;
using System.IO;
using Microsoft.Win32;

namespace Clicky.Windows.Configuration;

/// <summary>
/// "Start with Windows": a value under HKCU\...\CurrentVersion\Run pointing at the running exe. Per-user, so no admin
/// rights. The registry is the truth (the user may delete the value or move the exe); the config's
/// <see cref="ClickyConfiguration.StartWithWindows"/> follows it on start.
/// </summary>
internal static class WindowsStartupRegistration
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string RunValueName = "Pointling";

    private static string? CurrentExecutablePath => GetRegistrableExecutablePath(Environment.ProcessPath);

    /// <summary>The exe this process runs from; a `dotnet Clicky.dll` run has none worth registering.</summary>
    internal static string? GetRegistrableExecutablePath(string? processPath) =>
        processPath is { } && processPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
        && !Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? processPath : null;

    /// <summary>True when the Run value starts this exe (a value left by a copy elsewhere doesn't count).</summary>
    public static bool IsEnabled() => IsEnabled(Registry.CurrentUser, CurrentExecutablePath);

    /// <param name="userKey">HKCU, or a private hive in tests.</param>
    internal static bool IsEnabled(RegistryKey userKey, string? executablePath)
    {
        using RegistryKey? runKey = userKey.OpenSubKey(RunKeyPath);
        return executablePath is { } && IsRunCommandFor(runKey?.GetValue(RunValueName) as string, executablePath);
    }

    /// <summary>Writes or deletes the Run value; throws if the registry refuses (policy, permissions).</summary>
    [ExcludeFromCodeCoverage(Justification = "Writes the real HKCU Run key; tests run the overload below against a private hive.")]
    public static void SetEnabled(bool isEnabled) => SetEnabled(Registry.CurrentUser, isEnabled, CurrentExecutablePath);

    /// <param name="userKey">HKCU, or a private hive in tests.</param>
    internal static void SetEnabled(RegistryKey userKey, bool isEnabled, string? executablePath)
    {
        using RegistryKey runKey = userKey.CreateSubKey(RunKeyPath, writable: true);
        if (!isEnabled)
        {
            runKey.DeleteValue(RunValueName, throwOnMissingValue: false);
            return;
        }

        string registeredExecutablePath = executablePath
            ?? throw new InvalidOperationException("Pointling isn't running from its own .exe, so there is nothing to start with Windows.");
        runKey.SetValue(RunValueName, BuildRunCommand(registeredExecutablePath), RegistryValueKind.String);
    }

    /// <summary>Uninstall (Velopack's hook): deletes the Run value only when it starts this exe, never one left for another copy.</summary>
    [ExcludeFromCodeCoverage(Justification = "Writes the real HKCU Run key; tests run the overload below against a private hive.")]
    public static void RemoveForUninstall() => RemoveForUninstall(Registry.CurrentUser, CurrentExecutablePath);

    /// <param name="userKey">HKCU, or a private hive in tests.</param>
    internal static void RemoveForUninstall(RegistryKey userKey, string? executablePath)
    {
        if (IsEnabled(userKey, executablePath)) SetEnabled(userKey, isEnabled: false, executablePath);
    }

    /// <summary>Quoted, so a path with spaces isn't split into a program and arguments.</summary>
    internal static string BuildRunCommand(string executablePath) => $"\"{executablePath}\"";

    internal static bool IsRunCommandFor(string? runCommand, string executablePath)
    {
        if (string.IsNullOrWhiteSpace(runCommand)) return false;
        string trimmedCommand = runCommand.Trim();
        // The program is the quoted part, or everything before the first space when unquoted.
        string program = trimmedCommand.StartsWith('"') ? trimmedCommand[1..].Split('"')[0] : trimmedCommand.Split(' ')[0];
        try
        {
            return string.Equals(Path.GetFullPath(program), Path.GetFullPath(executablePath), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false; // A hand-edited value that isn't a path.
        }
    }
}
