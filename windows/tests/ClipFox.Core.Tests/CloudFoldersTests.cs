using ClipFox.Core;

namespace ClipFox.Core.Tests;

public class CloudFoldersTests
{
    private sealed class FakeEnv : ICloudEnvironment
    {
        public Dictionary<string, string> Env = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Dirs = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Files = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Drives = [];
        public Dictionary<string, string> Registry = new(StringComparer.OrdinalIgnoreCase);

        public string? GetEnvironmentVariable(string name) => Env.GetValueOrDefault(name);
        public bool DirectoryExists(string path) => Dirs.Contains(path);
        public string? ReadTextFile(string path) => Files.GetValueOrDefault(path);
        public IEnumerable<string> LogicalDrives() => Drives;
        public string? ReadUserRegistryValue(string subKey, string valueName) => Registry.GetValueOrDefault(subKey + "|" + valueName);
    }

    private static FakeEnv BaseEnv() => new()
    {
        Env = { ["USERPROFILE"] = @"C:\Users\me", ["LOCALAPPDATA"] = @"C:\Users\me\AppData\Local", ["APPDATA"] = @"C:\Users\me\AppData\Roaming" },
        Drives = [@"C:\", @"D:\", @"G:\"],
    };

    [Fact]
    public void DetectsAllProvidersThatExist()
    {
        var env = BaseEnv();
        env.Dirs.UnionWith([@"G:\My Drive", @"C:\Users\me\OneDrive - Contoso", @"C:\Users\me\OneDrive", @"C:\Users\me\Dropbox", @"D:\Dropbox (Acme)",
            @"C:\Users\me\iCloudDrive", @"C:\Users\me\Box"]);
        env.Env["OneDrive"] = @"C:\Users\me\OneDrive";
        env.Env["OneDriveConsumer"] = @"C:\Users\me\OneDrive";
        env.Env["OneDriveCommercial"] = @"C:\Users\me\OneDrive - Contoso";
        env.Files[@"C:\Users\me\AppData\Local\Dropbox\info.json"] =
            """{"personal": {"path": "C:\\Users\\me\\Dropbox", "host": 1}, "business": {"path": "D:\\Dropbox (Acme)"}}""";
        var found = CloudFolders.Detect(env);
        Assert.Equal(
        [
            ("Google Drive", @"G:\My Drive"),
            ("OneDrive (Personal)", @"C:\Users\me\OneDrive"),
            ("OneDrive (Work)", @"C:\Users\me\OneDrive - Contoso"),
            ("Dropbox", @"C:\Users\me\Dropbox"),
            ("Dropbox (Business)", @"D:\Dropbox (Acme)"),
            ("iCloud Drive", @"C:\Users\me\iCloudDrive"),
            ("Box", @"C:\Users\me\Box"),
        ], found);
    }

    [Fact]
    public void OnlyExistingFoldersAreReturned()
    {
        var env = BaseEnv();
        env.Env["OneDrive"] = @"C:\Users\me\OneDrive";   // env var set but folder gone
        env.Files[@"C:\Users\me\AppData\Roaming\Dropbox\info.json"] = """{"personal": {"path": "E:\\Gone"}}""";
        Assert.Empty(CloudFolders.Detect(env));
    }

    [Fact]
    public void GoogleDriveFromRegistryAndMirrorFolder()
    {
        var env = BaseEnv();
        env.Drives.Clear();
        env.Registry[@"Software\Google\DriveFS|DefaultMountPoint"] = "H";
        env.Registry[@"Software\Google\DriveFS|PerAccountPreferences"] =
            """{"per_account_preferences":[{"key":"123","value":{"mount_point_path":"J"}}]}""";
        env.Dirs.UnionWith([@"H:\My Drive", @"J:\My Drive", @"C:\Users\me\My Drive"]);
        var found = CloudFolders.Detect(env);
        Assert.Equal([@"H:\My Drive", @"J:\My Drive", @"C:\Users\me\My Drive"], found.Select(f => f.Path));
        Assert.All(found, f => Assert.Equal("Google Drive", f.Name));
    }

    [Fact]
    public void SingleOneDriveIsJustOneDriveAndDuplicatesCollapse()
    {
        var env = BaseEnv();
        env.Env["OneDrive"] = @"C:\Users\me\OneDrive\";
        env.Env["OneDriveConsumer"] = @"C:\Users\me\OneDrive";
        env.Dirs.Add(@"C:\Users\me\OneDrive");
        Assert.Equal([("OneDrive", @"C:\Users\me\OneDrive")], CloudFolders.Detect(env));
    }

    [Fact]
    public void HostileInputsAreIgnored()
    {
        Assert.Empty(CloudFolders.ParseDropboxInfo("not json"));
        Assert.Empty(CloudFolders.ParseDropboxInfo("[1,2]"));
        Assert.Empty(CloudFolders.ParseDropboxInfo("""{"personal": {"path": 5}}"""));
        var env = BaseEnv();
        env.Registry[@"Software\Google\DriveFS|PerAccountPreferences"] = "{broken";
        Assert.Empty(CloudFolders.GoogleDriveMountPoints(env));
        // The real environment never throws either.
        _ = CloudFolders.Detect();
    }
}
