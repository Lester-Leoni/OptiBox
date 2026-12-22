namespace Wc.Agent;

/// <summary>
/// Dev/test shim only: the shipped product is ONE file (OptiBox.exe --agent).
/// Tests spawn this exe to exercise the same AgentHost without WinForms.
/// </summary>
internal static class Program
{
    [MTAThread]
    private static int Main(string[] args)
    {
        // P1-8: the agent writes user-visible result lines too, so it follows --lang or the saved language.
        Wc.Core.Localization.UiLanguage? forced = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--lang", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                forced = Wc.Core.Localization.Loc.Parse(args[i + 1]);
            else if (args[i].StartsWith("--lang=", StringComparison.OrdinalIgnoreCase))
                forced = Wc.Core.Localization.Loc.Parse(args[i]["--lang=".Length..]);
        }
        Wc.Core.Localization.Loc.SetLanguage(
            forced ?? Wc.Core.Localization.Loc.Parse(Wc.Core.Settings.SettingsStore.Load().Language));
        return Wc.Core.Elevation.AgentHost.Run(args);
    }
}
