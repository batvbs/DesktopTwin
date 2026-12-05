using Xunit;

namespace DesktopTwin.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WindowsDesktopTestGroup
{
    public const string Name = "WindowsDesktop";
}
