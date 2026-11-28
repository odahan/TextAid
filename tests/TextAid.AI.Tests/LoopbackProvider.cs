using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TextAid.AI.Tests;

/// <summary>Hosts a single synthetic provider request on an ephemeral loopback port.</summary>
internal sealed class LoopbackProvider : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource shutdown = new(TimeSpan.FromSeconds(15));
    private readonly Task serve;

    internal LoopbackProvider(string response, string contentType, TimeSpan delay = default, int status = 200)
    {
        listener.Start();
        Endpoint = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        serve = ServeAsync(response, contentType, delay, status, shutdown.Token);
    }

    internal string Endpoint { get; }
    internal TaskCompletionSource<RequestData> Request { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task ServeAsync(string response, string contentType, TimeSpan delay, int status, CancellationToken token)
    {
        try
        {
            using TcpClient client = await listener.AcceptTcpClientAsync(token);
            await using NetworkStream stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            string requestLine = await reader.ReadLineAsync(token) ?? throw new EndOfStreamException();
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (await reader.ReadLineAsync(token) is { Length: > 0 } header)
            {
                int separator = header.IndexOf(':');
                headers.Add(header[..separator], header[(separator + 1)..].Trim());
            }

            var body = new StringBuilder();
            if (headers.TryGetValue("Transfer-Encoding", out string? encoding) && encoding == "chunked")
            {
                while (int.Parse(await reader.ReadLineAsync(token) ?? throw new EndOfStreamException(),
                    NumberStyles.HexNumber, CultureInfo.InvariantCulture) is int length && length > 0)
                {
                    await ReadBodyAsync(reader, body, length, token);
                    _ = await reader.ReadLineAsync(token);
                }
            }
            else if (headers.TryGetValue("Content-Length", out string? size))
            {
                await ReadBodyAsync(reader, body, int.Parse(size, CultureInfo.InvariantCulture), token);
            }

            Request.TrySetResult(new RequestData(requestLine.Split(' ')[1], headers.GetValueOrDefault("Authorization"), body.ToString()));
            await Task.Delay(delay, token);
            byte[] payload = Encoding.UTF8.GetBytes(response);
            byte[] responseHeaders = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status} Fixture\r\nContent-Type: {contentType}\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(responseHeaders, token);
            await stream.WriteAsync(payload, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Request.TrySetException(error);
            throw;
        }
    }

    private static async Task ReadBodyAsync(StreamReader reader, StringBuilder body, int length, CancellationToken token)
    {
        // The fixture requests carry ASCII JSON, so each wire byte is one character here.
        var buffer = new char[length];
        if (await reader.ReadBlockAsync(buffer.AsMemory(), token) != length) throw new EndOfStreamException();
        body.Append(buffer);
    }

    public async ValueTask DisposeAsync()
    {
        await shutdown.CancelAsync();
        try { await serve; }
        finally
        {
            listener.Stop();
            shutdown.Dispose();
        }
    }

    internal sealed record RequestData(string Path, string? Authorization, string Body);
}
