namespace Wc.Core.Localization;

/// <summary>Russian template → English text. Keys are the exact Russian literals from the code
/// (placeholders <c>{0}</c>, <c>{1}</c>… kept in order). Anything missing falls back to Russian,
/// so a forgotten line shows up as Russian text, never as an empty label.</summary>
internal static class EnStrings
{
    /// <summary>Templates that were defined twice (the last one wins). Kept for tests.</summary>
    internal static readonly List<string> Duplicates = [];

    internal static readonly Dictionary<string, string> Map = Build(
        EnReinstall.Pairs,
        EnAppInventory.Pairs,
        EnApp1.Pairs,
        EnApp2.Pairs,
        EnApp3.Pairs,
        EnApp4.Pairs,
        EnHome.Pairs,
        EnCore1.Pairs,
        EnCore2.Pairs,
        EnUpdateFlow.Pairs,
        EnStartup.Pairs,
        EnTools.Pairs,
        EnCustomize.Pairs,
        EnPlanV2.Pairs,
        EnPlanV3.Pairs,
        EnFeaturePack.Pairs,
        EnRedesign.Pairs);

    internal static int Count => Map.Count;

    private static Dictionary<string, string> Build(params (string Ru, string En)[][] chunks)
    {
        var capacity = 0;
        foreach (var chunk in chunks) capacity += chunk.Length;

        var map = new Dictionary<string, string>(capacity, StringComparer.Ordinal);
        foreach (var chunk in chunks)
        {
            foreach (var (ru, en) in chunk)
            {
                if (!map.TryAdd(ru, en)) Duplicates.Add(ru);
            }
        }
        return map;
    }
}
