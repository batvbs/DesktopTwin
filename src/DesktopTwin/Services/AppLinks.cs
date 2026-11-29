namespace DesktopTwin.Services;

public static class AppLinks
{
    public const string Repository = "crazysmile-PhD/DesktopTwin";

    public const string Issues = "https://github.com/" + Repository + "/issues";

    public const string Troubleshooting =
        "https://github.com/" + Repository + "/blob/main/docs/troubleshooting.md";

    public static string NewIssue(string? title = null)
    {
        var url = "https://github.com/" + Repository + "/issues/new?template=bug_report.yml";
        return string.IsNullOrWhiteSpace(title)
            ? url
            : url + "&title=" + System.Uri.EscapeDataString(title);
    }
}
