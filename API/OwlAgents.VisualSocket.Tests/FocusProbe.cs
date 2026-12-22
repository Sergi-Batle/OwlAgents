using System.Runtime.InteropServices;

namespace OwlAgents.VisualSocket.Tests;

// Observation only. No Activate/SetForegroundWindow/SendInput/cursor mutation exists in this harness.
internal sealed class FocusProbe
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _sampling;
    private long _samples, _foregroundChanges, _cursorChanges;
    internal FocusProbe()
    {
        _sampling = Task.Run(async () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var previous = GetForegroundWindow();
            var cursorOk = GetCursorPos(out var point);
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var current = GetForegroundWindow();
                    var ok = GetCursorPos(out var currentPoint);
                    _samples++;
                    if (current != previous) _foregroundChanges++;
                    if (cursorOk && ok && (point.X != currentPoint.X || point.Y != currentPoint.Y)) _cursorChanges++;
                    previous = current; point = currentPoint; cursorOk = ok;
                    await Task.Delay(20, _stop.Token);
                }
            }
            catch (OperationCanceledException) { }
        });
    }
    internal async Task<object> Finish()
    {
        _stop.Cancel();
        await _sampling;
        _stop.Dispose();
        return new { supported = OperatingSystem.IsWindows(), samples = _samples, foregroundChanges = _foregroundChanges,
            cursorChanges = _cursorChanges, activationRequired = false,
            focusVerdict = !OperatingSystem.IsWindows() || _samples == 0 ? "INCONCLUSIVE" :
                _foregroundChanges == 0 ? "NO_FOREGROUND_CHANGE_OBSERVED" : "INCONCLUSIVE_FOREGROUND_CHANGED",
            limitation = "20ms observation only; not P0 isolation proof; external user activity is not attributed to tests" };
    }
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out Point point);
    [StructLayout(LayoutKind.Sequential)] private struct Point { internal int X, Y; }
}
