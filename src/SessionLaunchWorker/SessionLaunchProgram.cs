using System;

namespace DesktopTwinSessionLaunchWorker
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            int parentId;
            if (args.Length != 3 || args[0] != "--launch-worker"
                || !int.TryParse(args[2], out parentId) || parentId <= 0) return 2;
            return SessionLaunchWorker.Run(args[1], parentId);
        }
    }
}
