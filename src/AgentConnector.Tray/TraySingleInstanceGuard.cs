namespace AgentConnector.Tray;

internal sealed class TraySingleInstanceGuard : IDisposable
{
    public const string DefaultMutexName = @"Local\AgentConnector.Tray.SingleInstance";

    private readonly Mutex _mutex;
    private bool _ownsMutex;
    private bool _disposed;

    public TraySingleInstanceGuard(string mutexName = DefaultMutexName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mutexName);
        _mutex = new Mutex(initiallyOwned: true, mutexName, out bool createdNew);
        // Do not call WaitOne(0) when createdNew is false: Win32 mutexes are reentrant
        // on the same thread, and if a previous process crashed without holding another
        // handle, the OS has already destroyed the kernel object so createdNew is true.
        _ownsMutex = createdNew;
    }

    public bool IsPrimaryInstance => _ownsMutex;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_ownsMutex)
        {
            _ownsMutex = false;
            try { _mutex.ReleaseMutex(); } catch (ApplicationException) { }
        }
        _mutex.Dispose();
    }
}
