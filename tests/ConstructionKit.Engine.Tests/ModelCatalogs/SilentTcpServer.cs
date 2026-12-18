using System.Net;
using System.Net.Sockets;

namespace Meshmakers.Octo.ConstructionKit.Engine.Tests.ModelCatalogs;

/// <summary>
///     A local TCP server that accepts every connection and never sends a byte: the shape of the GitHub Pages
///     connection that stayed ESTABLISHED without response headers and hung a CK build. Optionally it answers chosen
///     paths with a 200 and stays silent for all others.
/// </summary>
/// <remarks>
///     The client's connection is complete once the operating system queued it, before the accept loop took it. A test
///     that counts connections right after the client gave up therefore reads them with
///     <see cref="CountAcceptedConnectionsAsync" />, which waits until the accept loop has taken every queued connection.
/// </remarks>
internal sealed class SilentTcpServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly List<TcpClient> _clients = [];
    private readonly Dictionary<int, TaskCompletionSource<bool>> _probes = [];
    private readonly Func<string, string?>? _answer;
    private readonly TaskCompletionSource<bool> _firstConnectionAccepted =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _acceptedConnections;

    /// <param name="answer">Returns the body for a request path it answers ("404"/"500" for that status), null to stay
    /// silent.</param>
    public SilentTcpServer(Func<string, string?>? answer = null)
    {
        _answer = answer;
        _listener.Start();
        _ = AcceptLoopAsync();
    }

    public Uri BaseUri => new($"http://127.0.0.1:{Port}/catalog");

    private int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>
    ///     Connections the accept loop took so far (and never answered). It can lag behind the client; read
    ///     <see cref="CountAcceptedConnectionsAsync" /> after the client finished.
    /// </summary>
    public int AcceptedConnections => Volatile.Read(ref _acceptedConnections);

    /// <summary>Completes when the server accepted its first connection.</summary>
    public Task FirstConnectionAccepted => _firstConnectionAccepted.Task;

    /// <summary>
    ///     Returns the number of client connections once the accept loop took every connection the operating system
    ///     queued before this call: it connects a probe of its own and waits until the loop took it. The listener hands
    ///     out queued connections in arrival order, so all earlier connections are counted by then. The probe is not
    ///     counted.
    /// </summary>
    public async Task<int> CountAcceptedConnectionsAsync(CancellationToken cancellationToken)
    {
        using var probe = new TcpClient(AddressFamily.InterNetwork);
        probe.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var probePort = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        var taken = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_probes)
        {
            _probes.Add(probePort, taken);
        }

        await probe.ConnectAsync(IPAddress.Loopback, Port, cancellationToken).ConfigureAwait(false);
        await taken.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return AcceptedConnections;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                if (TakeProbe(client))
                {
                    continue;
                }

                lock (_clients)
                {
                    _clients.Add(client);
                }

                Interlocked.Increment(ref _acceptedConnections);
                _firstConnectionAccepted.TrySetResult(true);
                if (_answer != null)
                {
                    _ = AnswerAsync(client);
                }
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private bool TakeProbe(TcpClient client)
    {
        var remotePort = (client.Client.RemoteEndPoint as IPEndPoint)?.Port;
        TaskCompletionSource<bool>? taken;
        lock (_probes)
        {
            if (remotePort == null || !_probes.Remove(remotePort.Value, out taken))
            {
                return false;
            }
        }

        client.Dispose();
        taken.TrySetResult(true);
        return true;
    }

    private async Task AnswerAsync(TcpClient client)
    {
        try
        {
            var stream = client.GetStream();
            var reader = new StreamReader(stream, System.Text.Encoding.ASCII);
            var requestLine = await reader.ReadLineAsync(_stop.Token).ConfigureAwait(false);
            var path = requestLine?.Split(' ').ElementAtOrDefault(1) ?? "";
            var body = _answer!(path);
            if (body == null)
            {
                return; // silent: the connection stays open without a byte
            }

            // "404" and "500" answer with that status and no body; anything else is a 200 with that body.
            var status = body switch { "404" => "404 Not Found", "500" => "500 Internal Server Error", _ => "200 OK" };
            var payload = System.Text.Encoding.UTF8.GetBytes(status == "200 OK" ? body : "");
            var head = System.Text.Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(head, _stop.Token).ConfigureAwait(false);
            await stream.WriteAsync(payload, _stop.Token).ConfigureAwait(false);
            await stream.FlushAsync(_stop.Token).ConfigureAwait(false);
        }
        catch (Exception) when (_stop.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        lock (_clients)
        {
            foreach (var client in _clients)
            {
                client.Dispose();
            }
        }

        _stop.Dispose();
    }
}
