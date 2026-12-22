using AgentConnector.Ipc.Client;

namespace AgentConnector.Tray;

internal sealed class TrayApplicationContext : ApplicationContext
{
    private readonly SynchronizationContext _uiContext;
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _statusMenuItem;
    private readonly ContextMenuStrip _contextMenu;
    private readonly IpcPipeClient _client;
    private int _exiting;

    public TrayApplicationContext(IpcPipeClientOptions? clientOptions = null, bool startClient = true)
    {
        // Ensure a WindowsFormsSynchronizationContext is established on this UI thread
        // before capturing it; never fall back to updating WinForms controls from background threads.
        if (SynchronizationContext.Current is not WindowsFormsSynchronizationContext)
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        _uiContext = SynchronizationContext.Current!;

        _statusMenuItem = new ToolStripMenuItem(FormatStatusText(IpcClientState.Disconnected))
        {
            Enabled = false
        };

        var exitItem = new ToolStripMenuItem("終了");
        exitItem.Click += (_, _) => _ = ExitGracefullyAsync();

        _contextMenu = new ContextMenuStrip();
        _contextMenu.Items.Add(_statusMenuItem);
        _contextMenu.Items.Add(new ToolStripSeparator());
        _contextMenu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = FormatTooltipText(IpcClientState.Disconnected),
            ContextMenuStrip = _contextMenu,
            Visible = true
        };

        _client = new IpcPipeClient(clientOptions);
        _client.StateChanged += OnClientStateChanged;
        if (startClient)
            _client.Start();
    }

    internal string CurrentStatusText => _statusMenuItem.Text ?? string.Empty;

    internal void NotifyStateForTesting(IpcClientState state) => OnClientStateChanged(state);

    private void OnClientStateChanged(IpcClientState state)
    {
        if (Volatile.Read(ref _exiting) != 0)
            return;

        try
        {
            _uiContext.Post(_ => UpdateUi(state), null);
        }
        catch (InvalidOperationException)
        {
            // UI context has already shut down or been disposed (ObjectDisposedException derives from InvalidOperationException).
        }
    }

    private void UpdateUi(IpcClientState state)
    {
        if (Volatile.Read(ref _exiting) != 0 || _contextMenu.IsDisposed)
            return;

        try
        {
            _statusMenuItem.Text = FormatStatusText(state);
            _notifyIcon.Text = FormatTooltipText(state);
        }
        catch (InvalidOperationException)
        {
            // Controls disposed or handle unavailable during shutdown.
        }
    }

    private async Task ExitGracefullyAsync()
    {
        if (Interlocked.Exchange(ref _exiting, 1) != 0)
            return;

        _notifyIcon.Visible = false;
        _client.StateChanged -= OnClientStateChanged;
        try
        {
            await _client.DisposeAsync().ConfigureAwait(true);
        }
        finally
        {
            ExitThread();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _client.StateChanged -= OnClientStateChanged;
            if (Interlocked.Exchange(ref _exiting, 1) == 0)
            {
                try { _client.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
            }
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _contextMenu.Dispose();
        }
        base.Dispose(disposing);
    }

    internal static string FormatStatusText(IpcClientState state) => state switch
    {
        IpcClientState.Connected => "状態: サービス接続済み",
        IpcClientState.Connecting => "状態: サービス接続中",
        IpcClientState.VerifyingService => "状態: サービス検証中",
        IpcClientState.Handshaking => "状態: ハンドシェイク中",
        IpcClientState.Rejected => "状態: 接続拒否",
        IpcClientState.Stopped => "状態: 停止済み",
        _ => "状態: サービス未接続"
    };

    private static string FormatTooltipText(IpcClientState state)
    {
        string text = $"AgentConnector ({FormatStatusText(state)})";
        // NotifyIcon.Text must be under 64 characters on Windows Forms.
        return text.Length > 63 ? text[..63] : text;
    }
}
