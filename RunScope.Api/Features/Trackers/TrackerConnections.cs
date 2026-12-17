using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;

namespace RunScope.Api.Features.Trackers;

// One tracker's open TCP connection
public sealed class TrackerConnection(NetworkStream stream, string remote) : IDisposable
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public string Remote { get; } = remote;

    // Known once it's sent its first message
    public string? Imei { get; set; }

    public async Task SendAsync(string text, CancellationToken ct)
    {
        var bytes = Encoding.ASCII.GetBytes(text);
        await _writeLock.WaitAsync(ct);
        try
        {
            await stream.WriteAsync(bytes, ct);
            await stream.FlushAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Dispose() => _writeLock.Dispose();
}

// The trackers connected right now, by IMEI, so a queued command can go out
// the moment it's queued if its tracker happens to be connected
public sealed class TrackerConnections
{
    private readonly ConcurrentDictionary<string, TrackerConnection> _byImei = new();

    public void Register(string imei, TrackerConnection connection)
    {
        connection.Imei = imei;
        _byImei[imei] = connection;
    }

    // Only if it's still the current connection for that tracker; a
    // reconnect may already have replaced it
    public void Remove(TrackerConnection connection)
    {
        if (connection.Imei is { } imei)
            _byImei.TryRemove(new KeyValuePair<string, TrackerConnection>(imei, connection));
    }

    public TrackerConnection? Get(string imei) => _byImei.GetValueOrDefault(imei);

    public bool IsConnected(string imei) => _byImei.ContainsKey(imei);
}
