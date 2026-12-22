namespace Wc.Core.Safety;

/// <summary>P1-4: which restore points belong to this app. Creation writes a
/// "OptiBox: ..." description; rotation already deletes only such points, and the
/// UI's delete button uses the same rule - a point the user or Windows Update made is
/// never removed from OptiBox.</summary>
public static class RestorePointOwnership
{
    /// <summary>Descriptions of our points start exactly like this (creation and rotation
    /// share the constant, so the UI cannot drift away from the engine).</summary>
    public const string DescriptionPrefix = "OptiBox";

    public static bool IsOwn(string? description) =>
        !string.IsNullOrWhiteSpace(description) &&
        description.TrimStart().StartsWith(DescriptionPrefix, StringComparison.Ordinal);
}
