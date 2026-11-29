using System.Drawing;
using System.Windows.Forms;

namespace DesktopTwin.Interop;

internal sealed class RdpControlContainer : Panel
{
    internal RdpControlContainer(Control child)
    {
        BackColor = Color.Black;
        Margin = Padding.Empty;
        Padding = Padding.Empty;
        TabStop = false;
        Controls.Add(child);
        child.Dock = DockStyle.Fill;
    }
}
