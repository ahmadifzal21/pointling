using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

public class OnnxRuntimePreloadTests
{
    [Fact]
    public void Preload_LoadsTheCopyBesideTheExeByFullPath_AndSaysWhere()
    {
        List<string> loadedPaths = [];

        string logLine = OnnxRuntimePreload.Preload(@"D:\ClickyApp", path => { loadedPaths.Add(path); return true; });

        Assert.Equal([@"D:\ClickyApp\onnxruntime.dll"], loadedPaths);
        Assert.Equal(@"ONNX Runtime preloaded from D:\ClickyApp\onnxruntime.dll", logLine);
    }

    [Fact]
    public void Preload_WhenTheLoadFails_WarnsOnceAndLetsStartUpContinue()
    {
        string logLine = OnnxRuntimePreload.Preload(@"D:\ClickyApp", _ => false);

        Assert.Equal(@"Warning: couldn't preload ONNX Runtime from D:\ClickyApp\onnxruntime.dll; it will be found by name.", logLine);
    }
}
