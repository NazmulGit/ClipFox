using System.Text;
using ClipFox.Core.AccountSync;

namespace ClipFox.Core.Tests;

/// Unit tests for SensitiveDetector, OutboundFilter and the consent/settings state machine. All samples are the published
/// test values of design §14.1 or made-up strings that only match a pattern (no real credential).
public class AccountSyncFilterTests
{
    internal static class Samples
    {
        public const string Canary = "CF-CANARY-7f3a9c2e-b1d4-4e8f-a0c6-5d2b9e1f4a7c";
        public const string Card = "4111 1111 1111 1111";                 // published Luhn-valid test number
        public const string CardNearMiss = "4111 1111 1111 1112";         // Luhn fails
        public const string Iban = "GB82 WEST 1234 5698 7654 32";         // standard example IBAN
        public const string IbanNearMiss = "GB82 WEST 1234 5698 7654 33";
        public const string AwsDocKey = "AKIAIOSFODNN7EXAMPLE";           // AWS documentation example key id
        public const string AwsNearMiss = "AKIAIOSFODNN7EXAMP";           // AKIA + 14 characters
        public const string GitHubLike = "ghp_CFSYNTHmadeUpNotARealTokenAbCdEf0123"; // made up, matches the pattern only
        public static readonly string Pem = "-----BEGIN PRIVATE KEY-----\n" + Convert.ToBase64String(new SplitMix64Bytes(7).Take(96)) + "\n-----END PRIVATE KEY-----";
        public static readonly string Jwt = B64Url("{\"alg\":\"none\"}") + "." + B64Url("{\"sub\":\"cf-synth\"}") + ".";
        public const string Otp = "482913";

        public static string B64Url(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        public static IEnumerable<(string Name, string Text, string Source)> Positives() =>
        [
            ("card", Card, "test.exe"), ("iban", Iban, "test.exe"), ("aws", AwsDocKey, "test.exe"), ("github", GitHubLike, "test.exe"),
            ("pem", Pem, "test.exe"), ("jwt", Jwt, "test.exe"), ("otp", Otp, "authenticator.exe"),
        ];

        public static IEnumerable<(string Name, string Text)> NearMisses() =>
            [("card", CardNearMiss), ("iban", IbanNearMiss), ("aws", AwsNearMiss), ("otp-from-editor", Otp)];
    }

    /// Deterministic filler bytes (not a key).
    private sealed class SplitMix64Bytes(ulong seed)
    {
        private readonly SplitMix64 _r = new(seed);
        public byte[] Take(int n) => Enumerable.Range(0, n).Select(_ => (byte)_r.Next()).ToArray();
    }

    [Fact]
    public void DetectorFindsEveryPublishedSample_WithAndWithoutCanary()
    {
        var o = new SensitiveOptions();
        foreach (var (name, text, source) in Samples.Positives())
        {
            Assert.True(SensitiveDetector.Detect(text, o, source) != SensitiveKind.None, name);
            if (name != "otp") Assert.True(SensitiveDetector.Detect($"{text} {Samples.Canary}", o, source) != SensitiveKind.None, name + "+canary");
        }
        Assert.Equal(SensitiveKind.PaymentCard, SensitiveDetector.Detect(Samples.Card, o));
        Assert.Equal(SensitiveKind.Iban, SensitiveDetector.Detect(Samples.Iban, o));
        Assert.Equal(SensitiveKind.PrivateKey, SensitiveDetector.Detect(Samples.Pem, o));
        Assert.Equal(SensitiveKind.ApiToken, SensitiveDetector.Detect(Samples.Jwt, o));
        Assert.Equal(SensitiveKind.OneTimeCode, SensitiveDetector.Detect(Samples.Otp, o, mobile: true));
    }

    [Fact]
    public void DetectorIgnoresNearMisses()
    {
        var o = new SensitiveOptions();
        foreach (var (name, text) in Samples.NearMisses())
        {
            Assert.Equal(SensitiveKind.None, SensitiveDetector.Detect(text, o, "notepad.exe"));
            Assert.True(SensitiveDetector.Detect($"{text} {Samples.Canary}", o, "notepad.exe") == SensitiveKind.None, name);
        }
        Assert.Equal(SensitiveKind.None, SensitiveDetector.Detect("CF-SYNTH-TEXT-0001 https://example.com/cf/0001", o));
        Assert.Equal(SensitiveKind.None, SensitiveDetector.Detect("12345", o, mobile: true));   // too short for the mobile rule
    }

    [Fact]
    public void DetectorTogglesAndHighEntropyOffByDefault()
    {
        var token = "q7Zp2Lw9Xv4Rt1Kc8Bn3Mj6Hd0Fs5Ga";   // made-up high-entropy string
        Assert.Equal(SensitiveKind.None, SensitiveDetector.Detect(token, new SensitiveOptions()));
        Assert.Equal(SensitiveKind.HighEntropy, SensitiveDetector.Detect(token, new SensitiveOptions { HighEntropy = true }));
        Assert.Equal(SensitiveKind.None, SensitiveDetector.Detect(Samples.Card, new SensitiveOptions { PaymentCards = false }));
        Assert.Equal(SensitiveKind.None, SensitiveDetector.Detect(Samples.AwsDocKey, new SensitiveOptions { ApiTokens = false }));
        // only the first 100 000 characters are scanned
        Assert.Equal(SensitiveKind.None, SensitiveDetector.Detect(new string('x', 100_000) + " " + Samples.Card, new SensitiveOptions()));
        Assert.True(SensitiveDetector.Luhn("4111111111111111"));
        Assert.True(SensitiveDetector.IbanValid("GB82WEST12345698765432"));
    }

    [Fact]
    public void SettingsDefaultOff_ConsentStateMachine_RoundTrip()
    {
        var s = new AccountSyncSettings();
        Assert.Equal(AccountSyncMode.Off, s.Mode);
        Assert.False(s.IsOn);
        Assert.False(s.SetMode(AccountSyncMode.Automatic));   // no consent yet
        s.TurnOn(AccountSyncMode.ManualOnly, DateTimeOffset.FromUnixTimeSeconds(1_764_000_000));
        Assert.True(s.IsOn);
        Assert.Equal(AccountSyncSettings.CurrentConsentVersion, s.Consent!.Version);
        Assert.True(s.SetMode(AccountSyncMode.Automatic));
        s.TurnOff();
        Assert.False(s.IsOn);
        Assert.NotNull(s.Consent);

        var dir = TestUtil.TempDir();
        try
        {
            var path = Path.Combine(dir, AccountSyncSettings.FileName);
            s.Mode = AccountSyncMode.Automatic;
            s.RetentionDays = 365;    // over the hard max
            s.MaxItems = 99_999;
            s.MaxDevices = 50;
            s.Save(path);
            var back = AccountSyncSettings.Load(path);
            Assert.Equal(AccountSyncMode.Automatic, back.Mode);
            Assert.Equal(90, back.RetentionDays);
            Assert.Equal(5_000, back.MaxItems);
            Assert.Equal(20, back.MaxDevices);
            // a stale consent version turns sync off on load
            File.WriteAllText(path, "{\"mode\":\"Automatic\",\"consent\":{\"version\":0,\"acceptedAt\":\"2026-01-01T00:00:00+00:00\"},\"futureKey\":1}");
            var stale = AccountSyncSettings.Load(path);
            Assert.Equal(AccountSyncMode.Off, stale.Mode);
            stale.Save(path);
            Assert.Contains("futureKey", File.ReadAllText(path));
            // missing / broken file = defaults (Off)
            File.WriteAllText(path, "{ not json");
            Assert.Equal(AccountSyncMode.Off, AccountSyncSettings.Load(path).Mode);
            Assert.Equal(AccountSyncMode.Off, AccountSyncSettings.Load(Path.Combine(dir, "missing.json")).Mode);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void OldAppSettingsFileLoadsUnchanged()
    {
        // a 2.0.2-shaped settings.json (no account-sync keys) loads exactly as before; account sync lives in its own file
        var dir = TestUtil.TempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            const string old = "{\"maxEntries\":321,\"theme\":\"Dark\",\"hotkeys\":{\"activate\":{\"modifiers\":\"Ctrl\",\"key\":192}},\"someNewerKey\":true}";
            File.WriteAllText(path, old);
            var s = AppSettings.Load(path);
            Assert.Equal(321, s.MaxEntries);
            Assert.Equal("Dark", s.Theme);
            Assert.False(File.Exists(Path.Combine(dir, AccountSyncSettings.FileName)));
            s.Save(path);
            Assert.Contains("someNewerKey", File.ReadAllText(path));
            Assert.DoesNotContain("accountSync", File.ReadAllText(path), StringComparison.OrdinalIgnoreCase);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
