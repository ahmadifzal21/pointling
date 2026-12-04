using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net.Http;
using Microsoft.Win32;

namespace Clicky.Windows.Voice;

/// <summary>A Python the PC already has, from the registry entries Python's installers write (PEP 514).</summary>
internal sealed record PythonInstall(Version Version, string ExecutablePath);

/// <summary>
/// Gets Woof Juno ready to run, only once the user has picked it and accepted its licence: the pinned Woof files (checked by
/// SHA-256), a private Python environment with numpy in the Woof folder, and Python itself only if the PC has none (python.org's
/// signed installer, for this user, without touching PATH). Returns the environment's python.exe.
/// </summary>
internal sealed class WoofSetup(string woofFolder, HttpClient httpClient, Func<IReadOnlyList<PythonInstall>> findInstalledPythons,
    Func<string, IReadOnlyList<string>, CancellationToken, Task<(int ExitCode, string Output)>> runProcessAsync,
    IReadOnlyList<(string Path, long Size, string Sha256)> files, string filesBaseUrl, (string Url, string Sha256) pythonInstaller)
{
    /// <summary>The real setup: pinned Woof files, python.org's installer, the registry and real processes.</summary>
    [ExcludeFromCodeCoverage(Justification = "Wires the real registry, processes and pinned downloads; the setup is tested with fakes.")]
    public WoofSetup(string woofFolder, HttpClient httpClient)
        : this(woofFolder, httpClient, FindInstalledPythons, RunProcessAsync, WoofFiles, WoofBaseUrl, (PythonInstallerUrl, PythonInstallerSha256))
    {
    }

    /// <summary>Hugging Face moved the repo from ConwayResearch to LoyalAI; these are the files the Dec 2026 benchmark used.</summary>
    internal const string WoofRevision = "be702960539777fc3f698e54335276a8391b00f9";
    internal const string WoofBaseUrl = "https://huggingface.co/LoyalAI/Underdog-Woof/resolve/" + WoofRevision + "/";

    internal static readonly (string Path, long Size, string Sha256)[] WoofFiles =
    [
        ("LICENSE", 7612, "784c4a353d15f370ff387f74bde64f50a2041df9c6f2338c3d8a2f781b944de5"),
        ("NOTICE", 919, "0849de251c109869d24f8a0b520260afa10594334ae3d0c06b75e68be1e2c623"),
        ("underdog_woof/__init__.py", 3002, "aaacf02b28eabce10280a60c2699d4e40d4ca5aa22170d169b64943fee7849f7"),
        ("underdog_woof/normalize.py", 47736, "f6d7c39ec8a58bb6ab1d36ee6ee0eae3c543aac8dddaa29f4065e72706c7c044"),
        ("underdog_woof/respell.py", 4248, "6bf6bd4760474b991230a523d3f17b423012646737000b8974bd257875308a71"),
        ("underdog_woof/respell.tsv", 590622, "4c700d4015390bb6e34c1f7362f87ea75acfb45144d2fbc45cf00d5739b66abc"),
        ("underdog_woof/runtime.py", 15964, "e22d1e2a92f4d28c3784abbb889d77609dcecd1856bf6e65f03432b803a8d220"),
        ("underdog_woof/textsplit.py", 2982, "f46ae52b24fae666ebe1dc55ebf644da757f238f1bb0408a3cc2dadb39eaf6e8"),
        ("woof_int8.npz", 40595426, "d895fbbe84b8f4f461e3e94ab48b1164353b1988ce8d365f5aa8263d0de1203e"),
    ];

    internal const string PythonInstallerUrl = "https://www.python.org/ftp/python/3.14.10/python-3.14.10-amd64.exe";
    internal const string PythonInstallerSha256 = "92480239264744fe0386a1bd8275786fefa126e3129e56a68e22b52c73329965";

    /// <summary>For this user only, no PATH change, no py launcher or file associations: Clicky is the only one relying on it.</summary>
    internal static readonly IReadOnlyList<string> PythonInstallerArguments =
        ["/quiet", "InstallAllUsers=0", "PrependPath=0", "Include_launcher=0", "Include_test=0", "Shortcuts=0", "AssociateFiles=0"];

    /// <summary>numpy (Woof's one dependency) has wheels for every Python from 3.10 on.</summary>
    internal static readonly Version MinimumPython = new(3, 10);

    public string FolderPath => woofFolder;

    public string EnvironmentPython => Path.Combine(woofFolder, "venv", "Scripts", "python.exe");

    public async Task<string> EnsureReadyAsync(Action<string> report, CancellationToken cancellationToken)
    {
        foreach ((string path, long size, string sha256) in files)
        {
            string filePath = Path.Combine(woofFolder, path.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(filePath) && new FileInfo(filePath).Length == size) continue;
            await DownloadCheckedAsync(filesBaseUrl + path, filePath, sha256, "Woof Juno", report, cancellationToken);
        }

        if (!File.Exists(EnvironmentPython))
        {
            report("Setting up Woof Juno: looking for Python…");
            PythonInstall python = PickPython(findInstalledPythons()) ?? await InstallPythonAsync(report, cancellationToken);
            report($"Setting up Woof Juno: making its Python {python.Version.ToString(2)} environment…");
            await RunCheckedAsync(python.ExecutablePath, ["-m", "venv", Path.Combine(woofFolder, "venv")], "make Woof's Python environment", cancellationToken);
        }

        if ((await runProcessAsync(EnvironmentPython, ["-I", "-c", "import numpy"], cancellationToken)).ExitCode != 0)
        {
            report("Setting up Woof Juno: installing numpy…");
            await RunCheckedAsync(EnvironmentPython, ["-I", "-m", "pip", "install", "--disable-pip-version-check", "--no-input", "numpy>=1.24"],
                "install numpy", cancellationToken);
        }

        return EnvironmentPython;
    }

    /// <summary>The newest 3.10-or-later Python whose python.exe exists.</summary>
    internal static PythonInstall? PickPython(IReadOnlyList<PythonInstall> pythons) =>
        pythons.Where(python => python.Version >= MinimumPython && File.Exists(python.ExecutablePath))
            .OrderByDescending(python => python.Version).FirstOrDefault();

    private async Task<PythonInstall> InstallPythonAsync(Action<string> report, CancellationToken cancellationToken)
    {
        string installerPath = Path.Combine(woofFolder, "python-installer.exe");
        await DownloadCheckedAsync(pythonInstaller.Url, installerPath, pythonInstaller.Sha256, "the Python installer", report, cancellationToken);
        report("Setting up Woof Juno: this PC has no Python, installing Python 3.14 for you…");
        try
        {
            await RunCheckedAsync(installerPath, PythonInstallerArguments, "install Python", cancellationToken);
        }
        finally
        {
            File.Delete(installerPath);
        }
        return PickPython(findInstalledPythons()) ?? throw new InvalidOperationException("Python was installed but Pointling can't find it.");
    }

    private async Task DownloadCheckedAsync(string url, string filePath, string sha256, string description, Action<string> report,
        CancellationToken cancellationToken)
    {
        await ModelFileDownload.DownloadAsync(url, filePath, description,
            percent => report($"Setting up Woof Juno: downloading {Path.GetFileName(filePath)}: {percent}%"), httpClient, cancellationToken);
        string actualSha256;
        await using (FileStream file = File.OpenRead(filePath))
            actualSha256 = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(file, cancellationToken)).ToLowerInvariant();
        if (actualSha256 == sha256) return;
        File.Delete(filePath);
        throw new InvalidOperationException($"{Path.GetFileName(filePath)} from {description} didn't match its checksum, so it was deleted.");
    }

    private async Task RunCheckedAsync(string executable, IReadOnlyList<string> arguments, string purpose, CancellationToken cancellationToken)
    {
        (int exitCode, string output) = await runProcessAsync(executable, arguments, cancellationToken);
        if (exitCode != 0)
            throw new InvalidOperationException($"Couldn't {purpose} (exit code {exitCode}): {output.Trim().Split('\n')[^1].Trim()}");
    }

    [ExcludeFromCodeCoverage(Justification = "Reads the real registry; PickPython is tested with made-up installs.")]
    public static IReadOnlyList<PythonInstall> FindInstalledPythons()
    {
        List<PythonInstall> pythons = [];
        foreach (RegistryKey hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using RegistryKey? core = hive.OpenSubKey(@"Software\Python\PythonCore");
            if (core is null) continue;
            foreach (string tag in core.GetSubKeyNames())
            {
                using RegistryKey? installPath = core.OpenSubKey(tag + @"\InstallPath");
                string? executable = installPath?.GetValue("ExecutablePath") as string
                    ?? (installPath?.GetValue(null) is string folder ? Path.Combine(folder, "python.exe") : null);
                if (executable is not null && Version.TryParse(tag.Split('-')[0], out Version? version)) pythons.Add(new PythonInstall(version, executable));
            }
        }
        return pythons;
    }

    [ExcludeFromCodeCoverage(Justification = "Starts a real process; the setup steps are tested with a scripted runner.")]
    public static async Task<(int ExitCode, string Output)> RunProcessAsync(string executable, IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = new(executable, arguments)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        using Process process = Process.Start(startInfo)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> errors = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return (process.ExitCode, await output + await errors);
    }
}
