namespace OdtTelemetry;

internal sealed class StubLogger
{
    public void LogError(string _) { }
}

internal static class Plugin
{
    internal static StubLogger Log => null;
}
