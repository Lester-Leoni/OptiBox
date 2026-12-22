namespace Wc.Core.Safety;

/// <summary>Audit H-3: thrown when a mandatory safety gate refuses to open. The batch is
/// stopped BEFORE any mutation - nothing is applied and nothing is journalled.</summary>
public sealed class SafetyGateException(string message) : Exception(message);
