using System.Runtime.InteropServices;

namespace PrintCutStudio.App.Services;

/// <summary>
/// Samples real-time total Windows system CPU utilization using GetSystemTimes
/// (matching Task Manager's overall CPU % without external dependencies).
/// </summary>
internal sealed class SystemCpuUsageMonitor
{
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasBaseline;
    private int _lastPercent;

    public SystemCpuUsageMonitor()
    {
        if (TryReadSystemTimes(out ulong idle, out ulong kernel, out ulong user))
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasBaseline = true;
        }
    }

    public int SamplePercent()
    {
        if (!TryReadSystemTimes(out ulong idle, out ulong kernel, out ulong user))
            return _lastPercent;

        if (!_hasBaseline)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasBaseline = true;
            return _lastPercent;
        }

        ulong deltaIdle = idle >= _prevIdle ? idle - _prevIdle : 0;
        ulong deltaKernel = kernel >= _prevKernel ? kernel - _prevKernel : 0;
        ulong deltaUser = user >= _prevUser ? user - _prevUser : 0;

        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;

        ulong total = deltaKernel + deltaUser;
        if (total == 0)
            return _lastPercent;

        ulong busy = total > deltaIdle ? total - deltaIdle : 0;
        _lastPercent = Math.Clamp((int)Math.Round(100.0 * busy / total), 0, 100);
        return _lastPercent;
    }

    private static bool TryReadSystemTimes(out ulong idle, out ulong kernel, out ulong user)
    {
        idle = 0;
        kernel = 0;
        user = 0;
        try
        {
            if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
                return false;

            idle = ToUInt64(idleFt);
            kernel = ToUInt64(kernelFt);
            user = ToUInt64(userFt);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static ulong ToUInt64(FILETIME ft)
        => ((ulong)(uint)ft.dwHighDateTime << 32) | (uint)ft.dwLowDateTime;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public int dwLowDateTime;
        public int dwHighDateTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(
        out FILETIME idleTime,
        out FILETIME kernelTime,
        out FILETIME userTime);
}
