using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Clicky.Windows.Configuration;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

internal static class ConfiguredModelsFolder
{
    /// <summary>Benches and live tests load the models the app downloaded, so they look where the user's clicky.config.json points.</summary>
    [ModuleInitializer]
    internal static void UseTheAppsModelsFolder()
    {
        string configurationFilePath = ClickyConfigurationStore.ResolveDefaultConfigurationFilePath();
        if (!File.Exists(configurationFilePath))
        {
            return;
        }

        try
        {
            ModelFileDownload.UseModelsFolder(ClickyConfigurationStore.ParseConfigurationJson(File.ReadAllText(configurationFilePath)).ModelsFolder);
        }
        catch (Exception configurationReadException) when (configurationReadException is JsonException or IOException)
        {
            // A broken config leaves the default folder, as the app does.
        }
    }
}
