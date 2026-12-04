namespace Windows.UI.Composition
{
    // Unused by DesktopTwin. Only referenced by an unused GraphicsCaptureItem member.
    public class Visual
    {
    }
}

namespace Windows.System
{
    // Unused by DesktopTwin. Only referenced by an unused frame pool member.
    public class DispatcherQueue
    {
    }
}

namespace Windows.Storage
{
    // Unused by DesktopTwin. Only referenced by RandomAccessStreamReference members.
    public interface IStorageFile
    {
    }
}

namespace ABI.Windows.Storage
{
    internal static class IStorageFileMethods
    {
        internal static readonly global::System.Guid IID = global::System.Guid.Empty;
    }
}

namespace ABI.Windows.System
{
    internal static class DispatcherQueue
    {
        internal static global::Windows.System.DispatcherQueue FromAbi(global::System.IntPtr value) => null!;

        internal static void DisposeAbi(global::System.IntPtr value)
        {
        }
    }
}

namespace ABI.Windows.UI.Composition
{
    internal static class Visual
    {
        internal static global::WinRT.ObjectReferenceValue CreateMarshaler2(
            global::Windows.UI.Composition.Visual value) => default;
    }
}
