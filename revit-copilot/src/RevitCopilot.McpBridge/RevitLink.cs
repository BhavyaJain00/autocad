using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Core.Ipc;

namespace RevitCopilot.McpBridge;

/// <summary>Why <see cref="RevitLink.ToolsChanged"/> was raised.</summary>
public enum ToolsChangeReason
{
    /// <summary>A connection to Revit was established.</summary>
    Connected,

    /// <summary>The connection to Revit was lost.</summary>
    Disconnected,

    /// <summary>The add-in reported that its tool list changed.</summary>
    AddinNotification,
}

/// <summary>Thrown when no Revit instance with the add-in can be reached. The message is shown to the LLM.</summary>
public sealed class RevitUnavailableException : Exception
{
    /// <summary>Creates the exception.</summary>
    public RevitUnavailableException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>
/// Owns the bridge's pipe connection to the add-in: finds the Revit instance through discovery files, connects
/// lazily, reconnects after Revit restarts, and polls in the background while disconnected so the MCP client can
/// be told (tools/list_changed) when Revit tools become available.
/// </summary>
public sealed class RevitLink : IAsyncDisposable
{
    private const string ClientName = "RevitCopilotMcp";
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private readonly BridgeOptions _options;
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private PipeClient? _client;
    private Task? _watcher;

    /// <summary>Creates the link (no connection yet).</summary>
    public RevitLink(BridgeOptions options)
    {
        _options = options;
    }

    /// <summary>Raised when the set of Revit tools may have changed (connected, disconnected, add-in notification).</summary>
    public event Action<ToolsChangeReason>? ToolsChanged;

    /// <summary>The live client, or null when disconnected.</summary>
    public PipeClient? Current
    {
        get
        {
            var client = Volatile.Read(ref _client);
            return client is { IsConnected: true } ? client : null;
        }
    }

    /// <summary>Returns a connected, authenticated client, connecting if needed.</summary>
    /// <exception cref="RevitUnavailableException">Revit is not running / the add-in is not reachable.</exception>
    public async Task<PipeClient> GetClientAsync(CancellationToken cancellationToken)
    {
        if (Current is { } existing)
        {
            return existing;
        }

        await _connectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Current is { } raced)
            {
                return raced;
            }

            var instance = InstanceDiscovery.Find(_options.Pid, _options.InstancesDirectory);
            if (instance is null)
            {
                throw new RevitUnavailableException(_options.Pid is { } pid
                    ? $"Revit (process {pid}) with the AI Copilot add-in is not running. Ask the user to reopen Revit 2027 and the AI Copilot panel."
                    : "No running Revit 2027 with the AI Copilot add-in was found. Ask the user to start Revit 2027 (the add-in loads automatically) and try again.");
            }

            PipeClient client;
            try
            {
                client = await PipeClient.ConnectAsync(instance, ClientName, _options.ConnectTimeout, _options.SessionId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or JsonRpcException or UnauthorizedAccessException)
            {
                CopilotLog.Warn($"Could not connect to Revit {instance.Pid}", ex);
                throw new RevitUnavailableException(
                    $"Revit (process {instance.Pid}) was found but the AI Copilot add-in did not answer ({ex.Message}). Revit may be busy or starting; try again in a moment.",
                    ex);
            }

            client.Notification += OnNotification;
            _ = client.Completion.ContinueWith(_ => OnDisconnected(client), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            Volatile.Write(ref _client, client);
            CopilotLog.Info($"Connected to Revit {instance.Pid} ({client.Server.RevitVersion}, document '{client.Server.DocumentTitle}').");
            RaiseToolsChanged(ToolsChangeReason.Connected);
            return client;
        }
        finally
        {
            _connectLock.Release();
        }
    }

    /// <summary>
    /// Starts a background loop that tries to connect every few seconds while disconnected and raises
    /// <see cref="ToolsChanged"/> when it succeeds. Safe to call more than once.
    /// </summary>
    public void StartWatching()
    {
        if (_watcher is not null)
        {
            return;
        }

        _watcher = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                if (Current is null && InstanceDiscovery.Find(_options.Pid, _options.InstancesDirectory) is not null)
                {
                    try
                    {
                        await GetClientAsync(_stop.Token).ConfigureAwait(false);
                    }
                    catch (RevitUnavailableException)
                    {
                        // Keep polling.
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }

                try
                {
                    await Task.Delay(PollInterval, _stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        });
    }

    /// <summary>Stops polling and closes the pipe.</summary>
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_watcher is not null)
        {
            try
            {
                await _watcher.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected.
            }
        }

        if (Interlocked.Exchange(ref _client, null) is { } client)
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }

        _stop.Dispose();
    }

    private void OnNotification(string method, System.Text.Json.Nodes.JsonNode? parameters)
    {
        if (method == RpcMethods.ToolsChanged)
        {
            RaiseToolsChanged(ToolsChangeReason.AddinNotification);
        }
    }

    private void OnDisconnected(PipeClient client)
    {
        if (Interlocked.CompareExchange(ref _client, null, client) == client)
        {
            CopilotLog.Info($"Disconnected from Revit {client.Instance.Pid}.");
            RaiseToolsChanged(ToolsChangeReason.Disconnected);
        }
    }

    private void RaiseToolsChanged(ToolsChangeReason reason)
    {
        try
        {
            ToolsChanged?.Invoke(reason);
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("ToolsChanged handler failed", ex);
        }
    }
}
