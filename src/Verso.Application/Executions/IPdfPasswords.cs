namespace Verso.Application.Executions;

/// <summary>
/// Passwords the Protect PDF step makes itself (ADR 0056): derived from a key kept outside the database, the run, the step and the loop item,
/// so nothing is stored and the same inputs always give the same password. A password is never logged or put in a message.
/// </summary>
public interface IPdfPasswords
{
    /// <summary>False when no usable master key is configured; <see cref="Derive"/> then throws.</summary>
    bool IsConfigured { get; }

    string Derive(Guid executionId, string nodeId, int iteration, int length);

    /// <summary>A short, non-secret fingerprint of the derivation key, so a change of key can be told apart.</summary>
    string KeyId { get; }
}
