using System.Net;
using System.Net.Sockets;
using System.Text;

/// <summary>
/// A small HTTP/1.1 server for downloads, reachable only from this computer. OpenTunnel makes
/// it public, so every request is untrusted. HttpListener is not used because it needs http.sys,
/// which Wine supports only in part.
/// </summary>
internal sealed class ContentServer : IDisposable
{
	private const int MaxConnections = 32;
	private const int MaxRequestBytes = 8192;
	private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
	private static readonly TimeSpan ReplyTimeout = TimeSpan.FromMinutes(2);

	private readonly Func<string, HttpReply> _respond;
	private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
	private readonly CancellationTokenSource _stop = new();
	private readonly SemaphoreSlim _slots = new(MaxConnections);

	internal ContentServer(Func<string, HttpReply> respond)
	{
		_respond = respond;
		_listener.Start();
		Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
		_ = Accept(_stop.Token);
	}

	public int Port { get; }

	public void Dispose()
	{
		_stop.Cancel();
		_listener.Dispose();
	}

	private async Task Accept(CancellationToken stop)
	{
		while (!stop.IsCancellationRequested)
		{
			try
			{
				await _slots.WaitAsync(stop);
				try
				{
					_ = Serve(await _listener.AcceptSocketAsync(stop), stop);
				}
				catch
				{
					_slots.Release();
					throw;
				}
			}
			catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
			{
				return;
			}
			catch (SocketException)
			{
				// One failed connection must not stop the server.
				await Task.Delay(100, CancellationToken.None);
			}
		}
	}

	private async Task Serve(Socket socket, CancellationToken stop)
	{
		try
		{
			using (socket)
			using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop))
			{
				timeout.CancelAfter(RequestTimeout);
				string? request = await ReadRequest(socket, timeout.Token);
				if (request == null)
					return;
				timeout.CancelAfter(ReplyTimeout);
				var reply = Route(request);
				string head = $"HTTP/1.1 {reply.Status} {(HttpStatusCode)reply.Status}\r\nContent-Type: {reply.Type}\r\n"
					+ $"Content-Length: {reply.Body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
				await SendAll(socket, Encoding.ASCII.GetBytes(head), timeout.Token);
				await SendAll(socket, reply.Body, timeout.Token);
				socket.Shutdown(SocketShutdown.Send);
			}
		}
		catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
		{
			// The visitor left or was too slow.
		}
		catch (Exception ex)
		{
			Console.WriteLine($"[Join] Request failed: {ex.GetType().Name}");
		}
		finally
		{
			_slots.Release();
		}
	}

	private HttpReply Route(string request)
	{
		string[] parts = request.Split("\r\n", 2)[0].Split(' ');
		if (parts is not [var method, ['/', ..] target, "HTTP/1.1" or "HTTP/1.0"])
			return new(400, "text/plain", "Bad request"u8.ToArray());
		return method == "GET"
			? _respond(target.Split('?', 2)[0])
			: new(405, "text/plain", "Only GET is supported"u8.ToArray());
	}

	/// <summary>The request without its body, or null when the visitor sent nothing usable.</summary>
	private static async Task<string?> ReadRequest(Socket socket, CancellationToken timeout)
	{
		var buffer = new byte[MaxRequestBytes];
		int length = 0;
		while (length < buffer.Length)
		{
			int read = await socket.ReceiveAsync(buffer.AsMemory(length), timeout);
			if (read == 0)
				return null;
			length += read;
			if (buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) >= 0)
				return Encoding.ASCII.GetString(buffer, 0, length);
		}
		return null;
	}

	private static async Task SendAll(Socket socket, ReadOnlyMemory<byte> data, CancellationToken timeout)
	{
		while (data.Length > 0)
			data = data[await socket.SendAsync(data, timeout)..];
	}
}
