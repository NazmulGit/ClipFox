// Sensitive-pattern detector (design §6.2). Runs only on the device, on text formats (first 100 000 characters, the same
// cap as CopyRuleEngine.MaxRegexInput) with a 250 ms timeout per pattern. A match means "not auto-synced"; the user can
// still send the clip manually after a warning. Results are a kind only: content is never returned or logged.
// A regex timeout counts as a match (fail closed: the clip is not auto-synced).
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace ClipFox.Core.AccountSync;

public enum SensitiveKind { None = 0, PaymentCard, Iban, PrivateKey, ApiToken, OneTimeCode, HighEntropy, Timeout }

public static class SensitiveDetector
{
    public const int MaxInput = CopyRuleEngine.MaxRegexInput;
    public static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);
    private const RegexOptions Opts = RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture;

    private static readonly Regex CardCandidate = new(@"(?<![0-9])[0-9](?:[ \-]?[0-9]){12,18}(?![0-9])", Opts, Timeout);
    private static readonly Regex IbanCandidate = new(@"(?<![A-Za-z0-9])[A-Za-z]{2}[0-9]{2}(?:[ ]?[A-Za-z0-9]){11,30}(?![A-Za-z0-9])", Opts, Timeout);
    private static readonly Regex PemPrivateKey = new(@"-----BEGIN (RSA |EC |DSA |OPENSSH |ENCRYPTED )?PRIVATE KEY-----", Opts, Timeout);
    private static readonly Regex Tokens = new(
        @"(?<![A-Za-z0-9])(AKIA[0-9A-Z]{16}(?![0-9A-Z])|gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{22,}|xox[abpr]-[A-Za-z0-9\-]{10,}|sk-[A-Za-z0-9_\-]{32,}|AIza[0-9A-Za-z_\-]{35})",
        Opts, Timeout);
    private static readonly Regex Jwt = new(@"eyJ[A-Za-z0-9_\-]{2,}\.eyJ[A-Za-z0-9_\-]{2,}\.[A-Za-z0-9_\-]*", Opts, Timeout);
    private static readonly Regex Otp = new(@"^\s*[0-9]{4,8}\s*$", Opts, Timeout);
    private static readonly Regex OtpMobile = new(@"^\s*[0-9]{6,8}\s*$", Opts, Timeout);
    private static readonly Regex SingleToken = new(@"^\S{20,}$", Opts, Timeout);

    /// Desktop source apps after which a 4–8 digit clip is treated as a one-time code (process-name wildcards).
    public const string OtpSourceApps = "*authenticator*;*authy*;*2fa*;*otp*;*messages*;*whatsapp*;*telegram*;*signal*;*sms*;*phonelink*;*yourphone*";

    public static SensitiveKind Detect(string? text, SensitiveOptions o, string? sourceApp = null, bool mobile = false)
    {
        if (string.IsNullOrEmpty(text)) return SensitiveKind.None;
        var s = text.Length > MaxInput ? text[..MaxInput] : text;
        try
        {
            if (o.PrivateKeys && PemPrivateKey.IsMatch(s)) return SensitiveKind.PrivateKey;
            if (o.ApiTokens && (Tokens.IsMatch(s) || Jwt.IsMatch(s))) return SensitiveKind.ApiToken;
            if (o.PaymentCards)
                foreach (Match m in CardCandidate.Matches(s))
                    if (Luhn(m.Value)) return SensitiveKind.PaymentCard;
            if (o.Ibans)
                foreach (Match m in IbanCandidate.Matches(s))
                {
                    // the greedy candidate can swallow a following word ("… 7654 32 CF"): also try each space boundary
                    if (IbanValid(m.Value)) return SensitiveKind.Iban;
                    for (var cut = m.Value.LastIndexOf(' '); cut > 0; cut = m.Value.LastIndexOf(' ', cut - 1))
                        if (IbanValid(m.Value[..cut])) return SensitiveKind.Iban;
                }
            if (o.OneTimeCodes)
            {
                if (mobile ? OtpMobile.IsMatch(s) : Otp.IsMatch(s) && !string.IsNullOrEmpty(sourceApp) && CopyRuleEngine.WildcardMatch(OtpSourceApps, sourceApp))
                    return SensitiveKind.OneTimeCode;
            }
            if (o.HighEntropy)
            {
                var t = s.Trim();
                if (SingleToken.IsMatch(t) && ShannonBitsPerChar(t) >= 4.0) return SensitiveKind.HighEntropy;
            }
            return SensitiveKind.None;
        }
        catch (RegexMatchTimeoutException) { return SensitiveKind.Timeout; }
    }

    public static bool Luhn(string candidate)
    {
        var digits = candidate.Where(char.IsAsciiDigit).Select(c => c - '0').ToArray();
        if (digits.Length is < 13 or > 19) return false;
        var sum = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var d = digits[digits.Length - 1 - i];
            if (i % 2 == 1) { d *= 2; if (d > 9) d -= 9; }
            sum += d;
        }
        return sum % 10 == 0;
    }

    /// ISO 13616 check: move the first four characters to the end, letters → 10…35, value mod 97 == 1.
    public static bool IbanValid(string candidate)
    {
        var s = new string(candidate.Where(c => c != ' ').Select(char.ToUpperInvariant).ToArray());
        if (s.Length is < 15 or > 34 || !char.IsAsciiLetter(s[0]) || !char.IsAsciiLetter(s[1]) || !char.IsAsciiDigit(s[2]) || !char.IsAsciiDigit(s[3])) return false;
        var rearranged = s[4..] + s[..4];
        var sb = new StringBuilder();
        foreach (var c in rearranged)
        {
            if (char.IsAsciiDigit(c)) sb.Append(c);
            else if (char.IsAsciiLetterUpper(c)) sb.Append(c - 'A' + 10);
            else return false;
        }
        return BigInteger.Parse(sb.ToString(), System.Globalization.CultureInfo.InvariantCulture) % 97 == 1;
    }

    public static double ShannonBitsPerChar(string s)
    {
        if (s.Length == 0) return 0;
        var counts = new Dictionary<char, int>();
        foreach (var c in s) counts[c] = counts.GetValueOrDefault(c) + 1;
        double h = 0;
        foreach (var n in counts.Values) { var p = (double)n / s.Length; h -= p * Math.Log2(p); }
        return h;
    }
}
