using System;
using LLATIA.Agent.ComputerUse;
using LLATIA.Core.Text;
using LLATIA.Services;

namespace LLATIA.Desktop
{
    internal sealed class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            Utf8Text.ConfigureConsole();

            if (LlatiaDesktopMaintenanceService.TryRunMaintenanceMode(args, out var exitCode))
            {
                return exitCode;
            }

#if WINDOWS
            LlatiaDesktopMaintenanceService.RegisterPackagedReleaseInstaller(
                WindowsPackageUpdateLauncher.InstallAsync);

            ComputerUsePlatform.RegisterBackendFactory(static () => new WindowsNativeComputerUseBackend());

#endif
            return BackendHost.RunAsync().GetAwaiter().GetResult();
        }
    }
}
