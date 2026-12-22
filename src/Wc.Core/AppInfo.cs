using System.Reflection;
using System.Runtime.InteropServices;

namespace Wc.Core;

/// <summary>Facts about the running build. The version comes from VERSION.txt at build
/// time (Directory.Build.props), so the window title, the diagnostics page and the
/// shipped file properties can never drift apart.</summary>
public static class AppInfo
{
    public const string Name = "OptiBox";

    public static string Version { get; } = ReadVersion();

    public static string Runtime { get; } = RuntimeInformation.FrameworkDescription;

    public static string Title => $"{Name} {Version}";

    private static string ReadVersion()
    {
        try
        {
            var asm = typeof(AppInfo).Assembly;
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                // "3.0.0-alpha5+<commit>" from SourceLink - the suffix is not the version
                var plus = info.IndexOf('+');
                return (plus > 0 ? info[..plus] : info).Trim();
            }
            return asm.GetName().Version?.ToString(3) ?? Loc.Tr("неизвестно");
        }
        catch
        {
            return Loc.Tr("неизвестно");
        }
    }
}
