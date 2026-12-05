using System.IO;
using System.Net.Http;

namespace Clicky.Windows.Voice;

/// <summary>
/// Locates and downloads a Whisper GGML model ("base.en" -> ggml-base.en.bin) from the
/// whisper.cpp Hugging Face repository into %LOCALAPPDATA%\Clicky\models (see <see cref="ModelFileDownload"/>).
/// </summary>
internal static class WhisperModelFile
{
    // Pinned to one commit, so the files can't change under the hashes below.
    private const string ModelDownloadBaseUrl = "https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/";

    /// <summary>
    /// Every model at that commit, with its SHA-256 and size (from Hugging Face's file listing). Whisper parses the file natively,
    /// so it's checked on every load; a name not listed here is refused, since its file couldn't be checked.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, (string Sha256, long Size)> KnownModels = new Dictionary<string, (string, long)>
    {
        ["base-q5_1"] = ("422f1ae452ade6f30a004d7e5c6a43195e4433bc370bf23fac9cc591f01a8898", 59707625),
        ["base-q8_0"] = ("c577b9a86e7e048a0b7eada054f4dd79a56bbfa911fbdacf900ac5b567cbb7d9", 81768585),
        ["base"] = ("60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe", 147951465),
        ["base.en-q5_1"] = ("4baf70dd0d7c4247ba2b81fafd9c01005ac77c2f9ef064e00dcf195d0e2fdd2f", 59721011),
        ["base.en-q8_0"] = ("a4d4a0768075e13cfd7e19df3ae2dbc4a68d37d36a7dad45e8410c9a34f8c87e", 81781811),
        ["base.en"] = ("a03779c86df3323075f5e796cb2ce5029f00ec8869eee3fdfb897afe36c6d002", 147964211),
        ["large-v1"] = ("7d99f41a10525d0206bddadd86760181fa920438b6b33237e3118ff6c83bb53d", 3094623691),
        ["large-v2-q5_0"] = ("3a214837221e4530dbc1fe8d734f302af393eb30bd0ed046042ebf4baf70f6f2", 1080732091),
        ["large-v2-q8_0"] = ("fef54e6d898246a65c8285bfa83bd1807e27fadf54d5d4e81754c47634737e8c", 1656129691),
        ["large-v2"] = ("9a423fe4d40c82774b6af34115b8b935f34152246eb19e80e376071d3f999487", 3094623691),
        ["large-v3-q5_0"] = ("d75795ecff3f83b5faa89d1900604ad8c780abd5739fae406de19f23ecd98ad1", 1081140203),
        ["large-v3-turbo-q5_0"] = ("394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2", 574041195),
        ["large-v3-turbo-q8_0"] = ("317eb69c11673c9de1e1f0d459b253999804ec71ac4c23c17ecf5fbe24e259a1", 874188075),
        ["large-v3-turbo"] = ("1fc70f774d38eb169993ac391eea357ef47c88757ef72ee5943879b7e8e2bc69", 1624555275),
        ["large-v3"] = ("64d182b440b98d5203c4f9bd541544d84c605196c4f7b845dfa11fb23594d1e2", 3095033483),
        ["medium-q5_0"] = ("19fea4b380c3a618ec4723c3eef2eb785ffba0d0538cf43f8f235e7b3b34220f", 539212467),
        ["medium-q8_0"] = ("42a1ffcbe4167d224232443396968db4d02d4e8e87e213d3ee2e03095dea6502", 823369779),
        ["medium"] = ("6c14d5adee5f86394037b4e4e8b59f1673b6cee10e3cf0b11bbdbee79c156208", 1533763059),
        ["medium.en-q5_0"] = ("76733e26ad8fe1c7a5bf7531a9d41917b2adc0f20f2e4f5531688a8c6cd88eb0", 539225533),
        ["medium.en-q8_0"] = ("43fa2cd084de5a04399a896a9a7a786064e221365c01700cea4666005218f11c", 823382461),
        ["medium.en"] = ("cc37e93478338ec7700281a7ac30a10128929eb8f427dda2e865faa8f6da4356", 1533774781),
        ["small-q5_1"] = ("ae85e4a935d7a567bd102fe55afc16bb595bdb618e11b2fc7591bc08120411bb", 190085487),
        ["small-q8_0"] = ("49c8fb02b65e6049d5fa6c04f81f53b867b5ec9540406812c643f177317f779f", 264464607),
        ["small"] = ("1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b", 487601967),
        ["small.en-q5_1"] = ("bfdff4894dcb76bbf647d56263ea2a96645423f1669176f4844a1bf8e478ad30", 190098681),
        ["small.en-q8_0"] = ("67a179f608ea6114bd3fdb9060e762b588a3fb3bd00c4387971be4d177958067", 264477561),
        ["small.en"] = ("c6138d6d58ecc8322097e0f987c32f1be8bb0a18532a3f88f734d1bbf9c41e5d", 487614201),
        ["tiny-q5_1"] = ("818710568da3ca15689e31a743197b520007872ff9576237bda97bd1b469c3d7", 32152673),
        ["tiny-q8_0"] = ("c2085835d3f50733e2ff6e4b41ae8a2b8d8110461e18821b09a15c40c42d1cca", 43537433),
        ["tiny"] = ("be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21", 77691713),
        ["tiny.en-q5_1"] = ("c77c5766f1cef09b6b7d47f21b546cbddd4157886b3b5d6d4f709e91e66c7c2b", 32166155),
        ["tiny.en-q8_0"] = ("5bc2b3860aa151a4c6e7bb095e1fcce7cf12c7b020ca08dcec0c6d018bb7dd94", 43550795),
        ["tiny.en"] = ("921e4cf8686fdd993dcd081a5da5b6c365bfde1162e72b08d75ac75289920b1f", 77704715),
    };

    /// <summary>The model name comes from the editable config and ends up in a URL and a file path: only the models listed above.</summary>
    public static bool IsValidModelName(string whisperModelName) => KnownModels.ContainsKey(whisperModelName);

    /// <summary>Returns the cached model path, downloading it first if needed. Reports 0..100.</summary>
    public static Task<string> EnsureDownloadedAsync(string whisperModelName, Action<int> reportDownloadPercent,
        CancellationToken cancellationToken) =>
        EnsureDownloadedAsync(whisperModelName, reportDownloadPercent, ModelFileDownload.SharedModelDownloadHttpClient, ModelFileDownload.ModelsFolderPath, cancellationToken);

    /// <summary>Same, with the HTTP client, folder and model table passed in so tests can serve a model without the network.</summary>
    internal static async Task<string> EnsureDownloadedAsync(string whisperModelName, Action<int> reportDownloadPercent,
        HttpClient modelDownloadHttpClient, string modelsFolderPath, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, (string Sha256, long Size)>? knownModels = null)
    {
        if (!(knownModels ?? KnownModels).TryGetValue(whisperModelName, out (string Sha256, long Size) model))
        {
            throw new ArgumentException($"\"{whisperModelName}\" isn't a Whisper model name (try \"base.en\" or \"small.en\").");
        }

        string modelFilePath = Path.Combine(modelsFolderPath, $"ggml-{whisperModelName}.bin");
        if (!File.Exists(modelFilePath))
        {
            string modelDownloadUrl = ModelDownloadBaseUrl + $"ggml-{whisperModelName}.bin";
            await ModelFileDownload.DownloadAsync(modelDownloadUrl, modelFilePath, $"the Whisper model \"{whisperModelName}\"",
                reportDownloadPercent, modelDownloadHttpClient, cancellationToken, maximumByteCount: model.Size);
        }

        await ModelFileDownload.VerifyAsync(modelFilePath, model.Sha256, cancellationToken);
        return modelFilePath;
    }
}
