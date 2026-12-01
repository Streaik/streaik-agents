namespace Streaik.Agents;

internal sealed class AgentUpstreamStreamException(string? diagnostic) : IOException("The upstream did not complete the response.")
{
    internal string? Diagnostic { get; } = diagnostic;
}
