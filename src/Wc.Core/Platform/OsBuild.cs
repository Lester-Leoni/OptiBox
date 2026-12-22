using Microsoft.Win32;

namespace Wc.Core.Platform;

/// <summary>Windows build number for catalog applicability checks.</summary>
public static class OsBuild
{
    public static int Current()
    {
        try
        {
            using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var cv = key.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (cv?.GetValue("CurrentBuildNumber") is string s && int.TryParse(s, out var build))
                return build;
        }
        catch
        {
            // fall through to environment probe
        }
        // Last resort: Environment.OSVersion reports the real build on modern .NET.
        var v = Environment.OSVersion.Version;
        return v.Build;
    }
}
