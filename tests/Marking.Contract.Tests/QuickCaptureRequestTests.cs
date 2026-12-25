using System.Text;
using Cleanyfin.Marking;

namespace Marking.Contract.Tests;

[Trait("Category", "Marking")]
public sealed class QuickCaptureRequestTests
{
    [Fact]
    public void EmptyBodyDefaultsToBothModeAndStrictParserRejectsBadFields()
    {
        Assert.True(MarkingRequests.ParseQuickCapture(Encoding.UTF8.GetBytes("""{"viewers":"anyone"}""")).Value!.AnyViewer);
        Assert.False(MarkingRequests.ParseQuickCapture(Encoding.UTF8.GetBytes("""{"viewers":"own"}""")).Value!.AnyViewer);
        Assert.False(MarkingRequests.ParseQuickCapture(Encoding.UTF8.GetBytes("""{"viewers":"all"}""")).Accepted);

        var empty = MarkingRequests.ParseQuickCapture(ReadOnlyMemory<byte>.Empty);
        Assert.True(empty.Accepted);
        Assert.Equal("both", empty.Value!.Mode);
        Assert.Null(empty.Value.DeviceId);
        Assert.Null(empty.Value.DeviceName);
        Assert.Null(empty.Value.Category);

        var full = MarkingRequests.ParseQuickCapture(Encoding.UTF8.GetBytes(
            """{"deviceId":"dev-1","deviceName":"Living Room TV","category":"language","mode":"mark"}"""));
        Assert.True(full.Accepted);
        Assert.Equal(("dev-1", "Living Room TV", "language", "mark"),
            (full.Value!.DeviceId, full.Value.DeviceName, full.Value.Category, full.Value.Mode));

        var emptyDevice = MarkingRequests.ParseQuickCapture(Encoding.UTF8.GetBytes("""{"deviceName":"","mode":"handoff"}"""));
        Assert.True(emptyDevice.Accepted);
        Assert.Null(emptyDevice.Value!.DeviceName);
        Assert.Equal("handoff", emptyDevice.Value.Mode);

        Assert.Equal(MarkingRefusal.UnknownField,
            MarkingRequests.ParseQuickCapture(Encoding.UTF8.GetBytes("""{"userId":"spoof"}""")).Reason);
        Assert.Equal(MarkingRefusal.UnknownCategory,
            MarkingRequests.ParseQuickCapture(Encoding.UTF8.GetBytes("""{"category":"bogus"}""")).Reason);
        Assert.Equal(MarkingRefusal.InvalidValue,
            MarkingRequests.ParseQuickCapture(Encoding.UTF8.GetBytes("""{"mode":"auto"}""")).Reason);
    }
}
