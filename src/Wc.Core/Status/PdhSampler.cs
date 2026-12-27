using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace Wc.Core.Status;

/// <summary>W1: optional PDH disk-busy sampler (\PhysicalDisk(_Total)\% Disk Time via
/// PdhAddEnglishCounter so the counter name is locale-independent). Any PDH failure yields
/// null: the widget shows "н/д" instead of inventing a number.</summary>
public sealed class PdhDiskSampler : IDisposable
{
    private IntPtr _query;
    private IntPtr _counter;
    private bool _ok;
    private bool _disposed;

    public PdhDiskSampler()
    {
        try
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out _query) != 0) { _query = IntPtr.Zero; return; }
            if (PdhAddEnglishCounterW(_query, @"\PhysicalDisk(_Total)\% Disk Time", IntPtr.Zero, out _counter) != 0)
            {
                PdhCloseQuery(_query);
                _query = IntPtr.Zero;
                return;
            }
            _ok = PdhCollectQueryData(_query) == 0;
        }
        catch
        {
            _ok = false;
        }
    }

    /// <summary>Returns disk busy percent (0..100) or null when PDH is unavailable.</summary>
    public double? Sample()
    {
        if (!_ok || _disposed || _query == IntPtr.Zero) return null;
        try
        {
            if (PdhCollectQueryData(_query) != 0) return null;
            if (PdhGetFormattedCounterValue(_counter, PdhFmtDouble, out _, out var value) != 0) return null;
            if (double.IsNaN(value.doubleValue) || double.IsInfinity(value.doubleValue)) return null;
            return Math.Clamp(value.doubleValue, 0, 100);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { if (_query != IntPtr.Zero) PdhCloseQuery(_query); } catch { /* best-effort */ }
        _query = IntPtr.Zero;
        _counter = IntPtr.Zero;
    }

    private const uint PdhFmtDouble = 0x00000200;

    [StructLayout(LayoutKind.Explicit)]
    private struct PdhFmtCounterValue
    {
        [FieldOffset(0)] public long longValue;
        [FieldOffset(0)] public double doubleValue;
        [FieldOffset(0)] public IntPtr largeValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out PdhFmtCounterValue value);

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhCloseQuery(IntPtr query);
}

/// <summary>W1: network throughput from NetworkInterface statistics (no PDH, no WMI).
/// Computed as a delta between two samples; first call returns 0.</summary>
internal sealed class NetworkRateSampler
{
    private Dictionary<string, (long Rx, long Tx)> _previous = new(StringComparer.Ordinal);
    private long _prevTicks;

    public double SampleBytesPerSecond()
    {
        var current = new Dictionary<string, (long Rx, long Tx)>(StringComparer.Ordinal);
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var stats = nic.GetIPStatistics();
                current[nic.Id] = (stats.BytesReceived, stats.BytesSent);
            }
        }
        catch { return 0; }
        return Update(current, Environment.TickCount64);
    }

    internal double Update(Dictionary<string, (long Rx, long Tx)> current, long now)
    {
        double delta = 0;
        foreach (var (id, value) in current)
        {
            if (!_previous.TryGetValue(id, out var prior)) continue;
            if (value.Rx >= prior.Rx) delta += value.Rx - prior.Rx;
            if (value.Tx >= prior.Tx) delta += value.Tx - prior.Tx;
        }
        var elapsed = now - _prevTicks;
        _previous = current;
        _prevTicks = now;
        return elapsed <= 0 ? 0 : delta * 1000.0 / elapsed;
    }
}

public sealed record WidgetHotkey(uint Modifiers, uint VirtualKey, string Text);

/// <summary>W1: closed set of widget hotkeys. The string is stored in settings; parsing is
/// pure and testable, unknown values fall back to the default Ctrl+Alt+O.</summary>
public static class WidgetHotkeys
{
    public const string Default = "Ctrl+Alt+O";
    public const string None = "Нет";

    public static readonly IReadOnlyList<string> Choices = [Default, "Ctrl+Shift+O", "Ctrl+Alt+W", "Ctrl+Alt+P", None];

    public static string Normalize(string? text) =>
        Choices.FirstOrDefault(c => string.Equals(c, text?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Default;

    /// <summary>Returns null for "Нет" or an unparseable value.</summary>
    public static WidgetHotkey? Parse(string? text)
    {
        var value = Normalize(text);
        if (value == None) return null;
        var parts = value.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2) return null;
        uint mods = 0;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "ctrl": mods |= 0x0002; break;
                case "alt": mods |= 0x0001; break;
                case "shift": mods |= 0x0004; break;
                case "win": mods |= 0x0008; break;
                default: return null;
            }
        }
        var key = parts[^1].ToUpperInvariant();
        if (key.Length != 1) return null;
        var ch = key[0];
        if (ch is >= 'A' and <= 'Z') return new WidgetHotkey(mods, ch, value);
        if (ch is >= '0' and <= '9') return new WidgetHotkey(mods, ch, value);
        return null;
    }
}
