namespace TaVms.Install;

/// <summary>A manifest or allocation refusal meant for an operator: never contains secret values.</summary>
public sealed class ManifestException(string message, Exception? inner = null) : Exception(message, inner);
