using System.Runtime.InteropServices;
using System.ServiceProcess;
using HyperVManagerTray.Helpers;
using HyperVManagerTray.Models;

namespace HyperVManagerTray.Services;

/// <summary>Whether Hyper-V is enabled on this PC, and enabling it through the DISM API in-process.</summary>
internal static partial class HyperVFeature
{
    private const string FeatureName = "Microsoft-Hyper-V-All";
    private const string OnlineImage = "DISM_{53BFAE52-B167-4E2F-A258-0A37B57FF845}";
    private const int    UnknownFeature = unchecked((int)0x800F080C);

    public static bool IsEnabled()
    {
        var name = HyperVServiceNames.ServiceName(HyperVServiceKind.VirtualMachineManagement);
        var services = ServiceController.GetServices();
        try { return services.Any(s => string.Equals(s.ServiceName, name, StringComparison.OrdinalIgnoreCase)); }
        finally { foreach (var s in services) s.Dispose(); }
    }

    /// <summary>Enables Hyper-V and everything it needs. BLOCKING, for minutes. A restart finishes it.</summary>
    /// <exception cref="VmTransferException">Windows refused.</exception>
    public static void Enable(IProgress<int> progress)
    {
        Check(DismInitialize(0, null, null));
        try
        {
            Check(DismOpenSession(OnlineImage, null, null, out uint session));
            try
            {
                ProgressCallback report = (current, total, _) =>
                {
                    if (total > 0) progress.Report((int)Math.Min(100, current * 100UL / total));
                };
                int result = DismEnableFeature(session, FeatureName, null, 0, false, IntPtr.Zero, 0,
                    enableAll: true, IntPtr.Zero, Marshal.GetFunctionPointerForDelegate(report), IntPtr.Zero);
                GC.KeepAlive(report);
                Check(result);
            }
            finally { _ = DismCloseSession(session); }
        }
        finally { _ = DismShutdown(); }
    }

    private static void Check(int result)
    {
        // "Restart required" is success, and comes back either as the bare code or as a failure HRESULT.
        const int restartRequired = unchecked((int)0x80070BC2);
        if (result >= 0 || result == restartRequired) return;
        throw new VmTransferException(result == UnknownFeature
            ? "This edition of Windows does not include Hyper-V, so it cannot be enabled."
            : $"Windows could not enable Hyper-V (code 0x{result:X8}). Check that virtualisation is on in the PC's firmware settings, then try again.");
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void ProgressCallback(uint current, uint total, IntPtr userData);

    [DllImport("dismapi.dll", CharSet = CharSet.Unicode), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int DismInitialize(int logLevel, string? logFile, string? scratchDirectory);

    [DllImport("dismapi.dll", CharSet = CharSet.Unicode), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int DismOpenSession(string imagePath, string? windowsDirectory, string? systemDrive, out uint session);

    [DllImport("dismapi.dll", CharSet = CharSet.Unicode), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int DismEnableFeature(uint session, string featureName, string? identifier, int packageIdentifier,
        [MarshalAs(UnmanagedType.Bool)] bool limitAccess, IntPtr sourcePaths, uint sourcePathCount,
        [MarshalAs(UnmanagedType.Bool)] bool enableAll, IntPtr cancelEvent, IntPtr progress, IntPtr userData);

    [DllImport("dismapi.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int DismCloseSession(uint session);

    [DllImport("dismapi.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int DismShutdown();
}
