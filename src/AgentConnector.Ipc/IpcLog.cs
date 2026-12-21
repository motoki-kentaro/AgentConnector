namespace AgentConnector.Ipc;

public enum IpcLogLevel
{
    Information,
    Warning,
    Error
}

public interface IIpcLogger
{
    void Log(IpcLogLevel level, string eventCode, string message, Exception? exception = null);
}

public sealed class NullIpcLogger : IIpcLogger
{
    public static readonly NullIpcLogger Instance = new();

    private NullIpcLogger()
    {
    }

    public void Log(IpcLogLevel level, string eventCode, string message, Exception? exception = null)
    {
    }
}
