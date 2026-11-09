using Clicky.Windows.Configuration;
using Clicky.Windows.Tray;

namespace Clicky.Windows.Tests;

public sealed class BackendRoutingPickerRowsTests
{
    [Fact]
    public void Rows_AreAnswerAndFallback_OnlyFallbackOffersNone()
    {
        Assert.Equal(["Answer", "Fallback"], BackendRoutingPickerRows.All.Select(pickerRow => pickerRow.Title));
        Assert.DoesNotContain(null, BackendRoutingPickerRows.All[0].Options);
        Assert.Contains(null, BackendRoutingPickerRows.All[1].Options);
    }

    [Fact]
    public void EachRow_WritesItsOwnSetting()
    {
        ClickyConfiguration clickyConfiguration = new();

        BackendRoutingPickerRows.All[0].SetSelectedBackend(clickyConfiguration, ChatBackendKind.CloudflareWorker);
        BackendRoutingPickerRows.All[1].SetSelectedBackend(clickyConfiguration, null);

        Assert.Equal(ChatBackendKind.CloudflareWorker, clickyConfiguration.JobRouting.Answer);
        Assert.Null(clickyConfiguration.JobRouting.Fallback);
        Assert.Equal(ChatBackendKind.CloudflareWorker, BackendRoutingPickerRows.All[0].GetSelectedBackend(clickyConfiguration));
    }
}
