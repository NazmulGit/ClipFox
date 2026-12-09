using ClipFox.Core;
using ClipFox.Core.Upload;

namespace ClipFox.Core.Tests;

/// <summary>G7 N1: screenshot upload is off until the user picks a provider; a provider saved earlier is kept.</summary>
public class G7UploadDefaultTests
{
    [Fact]
    public void Upload_IsOffByDefault()
    {
        var s = new AppSettings();
        Assert.Equal("off", s.UploadProvider);
        Assert.Null(s.GetUploadProvider());
        Assert.Null(s.ToUploadConfig(_ => null));
    }

    [Fact]
    public void SavedProvider_IsKept()
    {
        var s = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{\"uploadProvider\":\"catbox\"}", AppSettings.JsonOptions)!;
        Assert.Equal(UploadProviderKind.Catbox, s.GetUploadProvider());
    }
}
