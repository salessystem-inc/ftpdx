using System.Text.RegularExpressions;

namespace FTPDX;

public static class LogSanitizer
{
    private static readonly Regex SecretMaskRegex = new(
        @"(?i)(\bPASS\s+|\bpassword\s*[:=]\s*|\bpwd\s*[:=]\s*|\bPassWord\s*=\s*|://[^:\s/]+:)([^\r\n\s;&@]+)",
        RegexOptions.Compiled);

    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return SecretMaskRegex.Replace(text, "$1***");
    }
}
