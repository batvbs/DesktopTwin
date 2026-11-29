using System;
using System.IO;

namespace DesktopTwin.Services;

internal static class ElevatedLaunchConsent
{
    public static string? Issue(string targetPath, string arguments)
    {
        return DpapiProtector.Protect(BuildPayload(targetPath, arguments));
    }

    public static bool IsValid(string? consent, string targetPath, string arguments)
    {
        if (string.IsNullOrWhiteSpace(consent))
        {
            return false;
        }

        var plain = DpapiProtector.Unprotect(consent);
        if (string.IsNullOrEmpty(plain))
        {
            return false;
        }

        return string.Equals(plain, BuildPayload(targetPath, arguments), StringComparison.Ordinal);
    }

    private static string BuildPayload(string targetPath, string arguments)
    {
        var normalizedPath = Path.GetFullPath(targetPath).ToLowerInvariant();
        return normalizedPath + "\0" + (arguments ?? string.Empty);
    }
}
