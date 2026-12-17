using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Options;

namespace RunScope.Api.Features.Trackers;

// Listens for trackers over TCP. Each connection is read as a stream of
// @Track messages, each ending in '$'.
public sealed class TrackerServer(
    TrackerService trackers,
    TrackerConnections connections,
    IOptions<TrackerOptions> options,
    ILogger<TrackerServer> log) : BackgroundService
{
    // Longer than any real message; anything bigger isn't a tracker
    private const int MaxMessageLength = 8192;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Enabled) return;

        var listener = new TcpListener(IPAddress.Any, settings.Port);
        try
        {
            listener.Start();
        }
        catch (SocketException ex)
        {
            log.LogError(ex, "Tracker listener couldn't start on port {Port}", settings.Port);
            return;
        }
        log.LogInformation("Listening for trackers on port {Port}", settings.Port);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(stoppingToken);
                _ = Task.Run(() => ServeAsync(client, stoppingToken), stoppingToken);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            listener.Stop();
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken stoppingToken)
    {
        var remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
        using var _ = client;
        using var connection = new TrackerConnection(client.GetStream(), remote);
        var stream = client.GetStream();
        var buffer = new byte[2048];
        var pending = new StringBuilder();
        var idle = TimeSpan.FromMinutes(options.Value.IdleTimeoutMinutes);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(idle);
                var read = await stream.ReadAsync(buffer, timeout.Token);
                if (read == 0) break;

                pending.Append(Encoding.ASCII.GetString(buffer, 0, read));
                foreach (var raw in TakeMessages(pending))
                {
                    var message = AtTrack.Parse(raw);
                    if (message is null)
                    {
                        log.LogDebug("Unrecognised tracker message from {Remote}: {Raw}", remote, raw);
                        continue;
                    }
                    try
                    {
                        await trackers.HandleAsync(connection, message, stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        log.LogError(ex, "Handling {Type} from tracker {Imei}", message.Type, message.Imei);
                    }
                }
                if (pending.Length > MaxMessageLength) break;
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        finally
        {
            connections.Remove(connection);
        }
    }

    // Whole messages from what's been read so far, leaving any partial one
    private static List<string> TakeMessages(StringBuilder pending)
    {
        var messages = new List<string>();
        var text = pending.ToString();
        var start = 0;
        int end;
        while ((end = text.IndexOf('$', start)) >= 0)
        {
            var message = text[start..end].Trim();
            if (message.Length > 0) messages.Add(message);
            start = end + 1;
        }
        pending.Remove(0, start);
        return messages;
    }
}
