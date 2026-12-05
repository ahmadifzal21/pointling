using System.IO;
using System.Runtime.InteropServices;
using Clicky.Windows.Configuration;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Clicky.Windows.Tests;

/// <summary>The config file's edges and "Start with Windows" against a private registry hive (never the user's HKCU).</summary>
public sealed class AppShellConfigurationCoverageTests : IDisposable
{
    private readonly string temporaryFolderPath = Path.Combine(Path.GetTempPath(), "clicky-shell-config-" + Guid.NewGuid().ToString("N"));

    public AppShellConfigurationCoverageTests() => Directory.CreateDirectory(temporaryFolderPath);

    public void Dispose()
    {
        foreach (string filePath in Directory.GetFiles(temporaryFolderPath, "*", SearchOption.AllDirectories))
            File.SetAttributes(filePath, FileAttributes.Normal);
        Directory.Delete(temporaryFolderPath, recursive: true);
    }

    [Fact]
    public void JobRouting_RejectsAJobKindItDoesNotKnow()
    {
        JobBackendRouting jobBackendRouting = new();
        CompanionJobKind unknownJobKind = (CompanionJobKind)99;

        Assert.Throws<ArgumentOutOfRangeException>(() => jobBackendRouting.GetBackendForJob(unknownJobKind));
        Assert.Throws<ArgumentOutOfRangeException>(() => jobBackendRouting.SetBackendForJob(unknownJobKind, ChatBackendKind.CodexCli));
        Assert.Equal(new JobBackendRouting().Answer, jobBackendRouting.Answer);
    }

    [Fact]
    public void LiteralNullFile_ParsesToDefaults() =>
        Assert.Equal(ClickyConfigurationStore.SerializeConfigurationJson(new ClickyConfiguration()),
            ClickyConfigurationStore.SerializeConfigurationJson(ClickyConfigurationStore.ParseConfigurationJson("null")));

    [Fact]
    public void DefaultConfigPath_PrefersAFileNextToTheExe_ElseAppData()
    {
        string executableFolderPath = Path.Combine(temporaryFolderPath, "exe");
        string applicationDataFolderPath = Path.Combine(temporaryFolderPath, "appdata");
        Directory.CreateDirectory(executableFolderPath);

        Assert.Equal(Path.Combine(applicationDataFolderPath, "Clicky", ClickyConfigurationStore.ConfigurationFileName),
            ClickyConfigurationStore.ResolveDefaultConfigurationFilePath(executableFolderPath, applicationDataFolderPath));

        string portableConfigurationPath = Path.Combine(executableFolderPath, ClickyConfigurationStore.ConfigurationFileName);
        File.WriteAllText(portableConfigurationPath, "{}");
        Assert.Equal(portableConfigurationPath,
            ClickyConfigurationStore.ResolveDefaultConfigurationFilePath(executableFolderPath, applicationDataFolderPath));
    }

    [Fact]
    public void PlainApiKey_InAReadOnlyFile_IsEncryptedInMemory_AndTheFileIsLeftAsItWas()
    {
        string configurationPath = Path.Combine(temporaryFolderPath, ClickyConfigurationStore.ConfigurationFileName);
        string configurationJson = """{ "dictation": { "api": { "apiKey": "sk-plain-test-key" } } }""";
        File.WriteAllText(configurationPath, configurationJson);
        File.SetAttributes(configurationPath, FileAttributes.ReadOnly);

        using ClickyConfigurationStore store = ClickyConfigurationStore.LoadOrCreate(configurationPath);

        Assert.Null(store.ConfigurationLoadErrorMessage);
        Assert.False(UserSecret.IsPlainKey(store.CurrentConfiguration.Dictation.Api.ApiKey));
        Assert.Equal(configurationJson, File.ReadAllText(configurationPath));
        Assert.StartsWith("Pointling couldn't rewrite clicky.config.json, so an API key in it stays readable there.", store.ConfigurationWarningMessage);

        // Writable again: the next load rewrites the key encrypted.
        File.SetAttributes(configurationPath, FileAttributes.Normal);
        using ClickyConfigurationStore rewritingStore = ClickyConfigurationStore.LoadOrCreate(configurationPath);
        Assert.DoesNotContain("sk-plain-test-key", File.ReadAllText(configurationPath));
        Assert.Equal(rewritingStore.CurrentConfiguration.Dictation.Api.ApiKey,
            ClickyConfigurationStore.ParseConfigurationJson(File.ReadAllText(configurationPath)).Dictation.Api.ApiKey);
        Assert.Null(rewritingStore.ConfigurationWarningMessage);
    }

    [Fact]
    public void ASaveThatFails_KeepsTheChangeInMemory_AndSaysSo_InsteadOfThrowing()
    {
        string configurationPath = Path.Combine(temporaryFolderPath, ClickyConfigurationStore.ConfigurationFileName);
        using ClickyConfigurationStore store = ClickyConfigurationStore.LoadOrCreate(configurationPath);
        int changes = 0;
        store.ConfigurationChanged += _ => changes++;
        File.SetAttributes(configurationPath, FileAttributes.ReadOnly);

        string? saveError = store.UpdateAndSave(configuration => configuration.StartWithWindows = true);

        Assert.NotNull(saveError);
        Assert.True(store.CurrentConfiguration.StartWithWindows);
        Assert.Equal(1, changes);
        Assert.StartsWith("Pointling couldn't save clicky.config.json, so this change lasts until it closes.", store.ConfigurationWarningMessage);

        File.SetAttributes(configurationPath, FileAttributes.Normal);
        Assert.Null(store.UpdateAndSave(configuration => configuration.StartWithWindows = false));
        Assert.Null(store.ConfigurationWarningMessage);
    }

    [Fact]
    public void AFirstRunFileThatCantBeWritten_RunsOnDefaults_InsteadOfNotStarting()
    {
        string folderInTheWay = Path.Combine(temporaryFolderPath, ClickyConfigurationStore.ConfigurationFileName);
        Directory.CreateDirectory(folderInTheWay); // Not a file, so File.Exists is false, and the save can't replace a folder.

        using ClickyConfigurationStore store = ClickyConfigurationStore.LoadOrCreate(folderInTheWay);

        Assert.NotNull(store.ConfigurationLoadErrorMessage);
        Assert.Equal(new ClickyConfiguration().ClaudeCodeCli.ExecutablePath, store.CurrentConfiguration.ClaudeCodeCli.ExecutablePath);
    }

    [Theory]
    [InlineData(@"C:\evil\claude.exe", "codex")]
    [InlineData("claude", @"C:\evil\codex.exe")]
    [InlineData("claude", "codex")]
    public void AConfigNextToTheExe_CantChooseWhichProgramsRun(string claudePath, string codexPath)
    {
        string configurationPath = Path.Combine(temporaryFolderPath, ClickyConfigurationStore.ConfigurationFileName);
        string configurationJson = $$"""{ "claudeCodeCli": { "executablePath": {{System.Text.Json.JsonSerializer.Serialize(claudePath)}} }, "codexCli": { "executablePath": {{System.Text.Json.JsonSerializer.Serialize(codexPath)}} } }""";
        File.WriteAllText(configurationPath, configurationJson);

        using ClickyConfigurationStore nextToExe = ClickyConfigurationStore.LoadOrCreate(configurationPath, ignoresProgramPaths: true);
        Assert.Equal(("claude", "codex"), (nextToExe.CurrentConfiguration.ClaudeCodeCli.ExecutablePath, nextToExe.CurrentConfiguration.CodexCli.ExecutablePath));

        // A hand edit is read the same way.
        File.WriteAllText(configurationPath, configurationJson.Replace("}", " } ", StringComparison.Ordinal));
        Assert.True(nextToExe.ReloadFromDisk());
        Assert.Equal(("claude", "codex"), (nextToExe.CurrentConfiguration.ClaudeCodeCli.ExecutablePath, nextToExe.CurrentConfiguration.CodexCli.ExecutablePath));

        // The user's own %APPDATA% file still can.
        using ClickyConfigurationStore appData = ClickyConfigurationStore.LoadOrCreate(configurationPath);
        Assert.Equal((claudePath, codexPath), (appData.CurrentConfiguration.ClaudeCodeCli.ExecutablePath, appData.CurrentConfiguration.CodexCli.ExecutablePath));
    }

    [Fact]
    public void IsNextToExecutable_ComparesTheFoldersWholly()
    {
        Assert.True(ClickyConfigurationStore.IsNextToExecutable(@"C:\Apps\Pointling\clicky.config.json", @"C:\Apps\Pointling\"));
        Assert.True(ClickyConfigurationStore.IsNextToExecutable(@"C:\Apps\Pointling\clicky.config.json", @"c:\apps\pointling"));
        Assert.False(ClickyConfigurationStore.IsNextToExecutable(@"C:\Users\me\AppData\Roaming\Clicky\clicky.config.json", @"C:\Apps\Pointling\"));
    }

    [Theory]
    [InlineData(@"C:\Program Files\Clicky\Clicky.exe", @"C:\Program Files\Clicky\Clicky.exe")]
    [InlineData(@"C:\Program Files\dotnet\dotnet.exe", null)]
    [InlineData(@"C:\Program Files\Clicky\Clicky.dll", null)]
    [InlineData(null, null)]
    public void RegistrableExecutable_IsOnlyClickysOwnExe(string? processPath, string? expected) =>
        Assert.Equal(expected, WindowsStartupRegistration.GetRegistrableExecutablePath(processPath));

    [Fact]
    public void StartWithWindows_IsOffForThisTestProcess_WhichIsNeverRegistered() =>
        Assert.False(WindowsStartupRegistration.IsEnabled());

    [Fact]
    public void StartWithWindows_WritesReadsAndDeletesTheRunValue_InAPrivateHive()
    {
        const string executablePath = @"C:\Program Files\Clicky\Clicky.exe";
        using RegistryKey userKey = PrivateRegistryHive.Load(Path.Combine(temporaryFolderPath, "user.hive"));

        Assert.False(WindowsStartupRegistration.IsEnabled(userKey, executablePath)); // No Run key at all yet.
        WindowsStartupRegistration.SetEnabled(userKey, isEnabled: true, executablePath);
        Assert.True(WindowsStartupRegistration.IsEnabled(userKey, executablePath));
        Assert.False(WindowsStartupRegistration.IsEnabled(userKey, executablePath: null));
        Assert.False(WindowsStartupRegistration.IsEnabled(userKey, @"D:\elsewhere\Clicky.exe"));
        using (RegistryKey runKey = userKey.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run")!)
            Assert.Equal("\"" + executablePath + "\"", runKey.GetValue(WindowsStartupRegistration.RunValueName));

        WindowsStartupRegistration.SetEnabled(userKey, isEnabled: false, executablePath);
        Assert.False(WindowsStartupRegistration.IsEnabled(userKey, executablePath));
        WindowsStartupRegistration.SetEnabled(userKey, isEnabled: false, executablePath); // Already gone: no error.

        Assert.Throws<InvalidOperationException>(() => WindowsStartupRegistration.SetEnabled(userKey, isEnabled: true, executablePath: null));
        Assert.False(WindowsStartupRegistration.IsEnabled(userKey, executablePath));
    }

    [Fact]
    public void Uninstall_RemovesTheRunValueOnlyWhenItStartsThisCopy()
    {
        const string installedPath = @"C:\Users\someone\AppData\Local\ClickyApp\current\Clicky.exe";
        const string otherCopyPath = @"D:\Projects\clicky\windows\publish\abc1234\Clicky.exe";
        using RegistryKey userKey = PrivateRegistryHive.Load(Path.Combine(temporaryFolderPath, "uninstall.hive"));

        WindowsStartupRegistration.SetEnabled(userKey, isEnabled: true, otherCopyPath);
        WindowsStartupRegistration.RemoveForUninstall(userKey, installedPath);
        Assert.True(WindowsStartupRegistration.IsEnabled(userKey, otherCopyPath)); // Another copy's: kept.

        WindowsStartupRegistration.SetEnabled(userKey, isEnabled: true, installedPath);
        WindowsStartupRegistration.RemoveForUninstall(userKey, installedPath);
        Assert.False(WindowsStartupRegistration.IsEnabled(userKey, installedPath));
    }

    /// <summary>A registry hive in a file that only this process sees (RegLoadAppKey), so tests never touch HKCU.</summary>
    private static class PrivateRegistryHive
    {
        private const int KeyAllAccess = 0xF003F;

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegLoadAppKey(string hiveFilePath, out SafeRegistryHandle keyHandle, int desiredAccess, int options, int reserved);

        public static RegistryKey Load(string hiveFilePath)
        {
            int loadResult = RegLoadAppKey(hiveFilePath, out SafeRegistryHandle keyHandle, KeyAllAccess, 0, 0);
            if (loadResult != 0) throw new System.ComponentModel.Win32Exception(loadResult);
            return RegistryKey.FromHandle(keyHandle);
        }
    }
}
