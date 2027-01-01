using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace SimpleSync.Networking;

internal sealed class LocalSyncServer(int port, Func<bool> connected, Func<bool> busy, Func<Task> sync, Action<string> report)
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private WebApplication? _app;
    private volatile string? _endpoint;
    private int _syncing;

    internal string? Endpoint => _endpoint;

    // Peer arrivals and departures can race. Recheck membership inside the
    // gate so an old notification cannot reopen a disconnected session.
    internal async Task RefreshAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!connected())
            {
                if (_app == null) return;
                try { await _app.DisposeAsync().ConfigureAwait(false); }
                finally { _app = null; _endpoint = null; }
                Trace.TraceInformation("mesh.http.stopped");
                return;
            }
            if (_app != null) return;

            // Ignore appsettings and ASPNETCORE_URLS. Only the loopback socket
            // belongs to this service, independent of discovery and NAT.
            var builder = WebApplication.CreateEmptyBuilder(new());
            builder.WebHost.UseSockets().UseKestrelCore().ConfigureKestrel(options =>
            {
                options.Listen(IPAddress.Loopback, port);
                options.AddServerHeader = false;
                options.Limits.MaxConcurrentConnections = 16;
                options.Limits.MaxRequestBodySize = 0;
            });
            var server = builder.Build();
            try
            {
                server.Run(HandleAsync);
                await server.StartAsync().ConfigureAwait(false);
                _endpoint = server.Urls.Single();
                _app = server;
                Trace.TraceInformation("mesh.http.started endpoint={0}", _endpoint);
            }
            catch
            {
                await server.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("mesh.http.unavailable port={0} reason={1}", port, ex.Message);
            if (connected()) report($"Local sync API unavailable on port {port}: {ex.Message}");
        }
        finally { _lifecycle.Release(); }
    }

    private async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        // Reject browser cross-origin submissions and unexpected Host names.
        if (request.Headers.ContainsKey("Origin") ||
            !(request.Host.Host == "127.0.0.1" || request.Host.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
            response.StatusCode = StatusCodes.Status403Forbidden;
        else if (request.Path.Value != "/sync")
            response.StatusCode = StatusCodes.Status404NotFound;
        else if (!HttpMethods.IsPost(request.Method))
        {
            response.Headers.Allow = "POST";
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
        }
        else if (request.ContentLength > 0 || request.Headers.ContainsKey("Transfer-Encoding"))
            response.StatusCode = StatusCodes.Status400BadRequest;
        else if (!connected())
            response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        else if (busy() || Interlocked.Exchange(ref _syncing, 1) != 0)
            response.StatusCode = StatusCodes.Status409Conflict;
        else
        {
            try
            {
                await sync().ConfigureAwait(false);
                response.StatusCode = StatusCodes.Status204NoContent;
            }
            catch (InvalidOperationException)
            {
                response.StatusCode = StatusCodes.Status409Conflict;
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("mesh.http.sync_failed reason={0}", ex.Message);
                response.StatusCode = StatusCodes.Status500InternalServerError;
            }
            finally { Volatile.Write(ref _syncing, 0); }
        }
    }
}
