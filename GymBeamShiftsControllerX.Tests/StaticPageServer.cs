using System.Net;
using System.Net.Sockets;

namespace GymBeamShiftsControllerX.Tests;

/// <summary>
/// Serves the pages of one directory on 127.0.0.1. Chrome sometimes drops the localStorage of a file:// page when it
/// reloads, and the scenarios keep their state there; a page with an http origin keeps it.
/// </summary>
internal sealed class StaticPageServer : IDisposable
{
    private readonly string _directory;
    private readonly string _origin;
    private readonly HttpListener _listener = new();

    public StaticPageServer(string directory)
    {
        _directory = directory;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            _origin = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
        }

        _listener.Prefixes.Add(_origin);
        _listener.Start();
        _ = ServeAsync();
    }

    public string UrlOf(string path) => _origin + Path.GetFileName(path);

    public void Dispose() => _listener.Close();

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            try
            {
                HttpListenerContext context = await _listener.GetContextAsync();
                string path = Path.Combine(_directory, Path.GetFileName(context.Request.Url!.LocalPath));
                using HttpListenerResponse response = context.Response;
                if (!File.Exists(path))
                {
                    response.StatusCode = 404;
                    continue;
                }

                response.ContentType = "text/html; charset=utf-8";
                await response.OutputStream.WriteAsync(await File.ReadAllBytesAsync(path));
            }
            catch (Exception error) when (error is HttpListenerException or ObjectDisposedException or InvalidOperationException or IOException)
            {
                // The browser closed the connection, or the test is over and the listener is closed.
            }
        }
    }
}
