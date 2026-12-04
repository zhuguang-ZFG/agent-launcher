using System.Text.RegularExpressions;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static class SensitiveTextRedactor
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    private static readonly Regex ApiKeyRegex = new(
        @"\b(?:sk-(?:proj-|ant-api\d+-)?[A-Za-z0-9_-]{12,}|AIza[0-9A-Za-z_-]{20,}|ghp_[0-9A-Za-z]{20,}|xoxb-[0-9A-Za-z-]{16,})\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex BearerHeaderRegex = new(
        @"(?i)(\bAuthorization\s*:\s*)(?:Bearer\s+)?[A-Za-z0-9._~+/=-]{8,}\b|(?i)(\bBearer\s+)[A-Za-z0-9._~+/=-]{8,}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex WindowsUserPathRegex = new(
        @"(?i)\b([A-Za-z]:\\Users\\)([^\\/:*?""<>|\r\n]+)((?:\\[^\r\n""'<>|]*)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex EmailRegex = new(
        @"\b[A-Za-z0-9._%+-]{1,64}@[A-Za-z0-9.-]{1,253}\.[A-Za-z]{2,16}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex PhoneRegex = new(
        @"(?<!\w)(?:\+?86[- ]?)?1[3-9]\d{9}(?!\w)|(?<!\w)\+\d{1,3}[- ]?\d{3,4}[- ]?\d{4,6}(?!\w)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    public static RedactionResult Redact(string? input, RedactionOptions? options = null)
    {
        if (string.IsNullOrEmpty(input)) return new RedactionResult(input ?? "", 0, []);
        options ??= new RedactionOptions();
        var text = input;
        var count = 0;
        var categories = new List<string>();

        if (options.RedactBearerTokens)
        {
            var matched = 0;
            text = BearerHeaderRegex.Replace(text, m =>
            {
                matched++;
                if (m.Groups[1].Success) return m.Groups[1].Value + "[REDACTED_TOKEN]";
                if (m.Groups[2].Success) return m.Groups[2].Value + "[REDACTED_TOKEN]";
                return "[REDACTED_TOKEN]";
            });
            if (matched > 0) { count += matched; categories.Add("BearerToken"); }
        }

        if (options.RedactApiKeys)
        {
            var matched = 0;
            text = ApiKeyRegex.Replace(text, _ => { matched++; return "[REDACTED_API_KEY]"; });
            if (matched > 0) { count += matched; categories.Add("ApiKey"); }
        }

        if (options.RedactPrivatePaths)
        {
            var matched = 0;
            text = WindowsUserPathRegex.Replace(text, m =>
            {
                if (string.Equals(m.Groups[2].Value, "<USER>", StringComparison.Ordinal)) return m.Value;
                matched++;
                return m.Groups[1].Value + "<USER>" + m.Groups[3].Value;
            });
            if (matched > 0) { count += matched; categories.Add("PrivatePath"); }
        }

        if (options.RedactEmailsAndPhones)
        {
            var emailMatched = 0;
            text = EmailRegex.Replace(text, _ => { emailMatched++; return "[REDACTED_EMAIL]"; });
            if (emailMatched > 0) { count += emailMatched; categories.Add("Email"); }

            var phoneMatched = 0;
            text = PhoneRegex.Replace(text, _ => { phoneMatched++; return "[REDACTED_PHONE]"; });
            if (phoneMatched > 0) { count += phoneMatched; categories.Add("Phone"); }
        }

        return new RedactionResult(text, count, categories);
    }
}
