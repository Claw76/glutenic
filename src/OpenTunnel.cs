using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;

/// <summary>
/// Runs opentunnel.exe and keeps it running, to give a local port a public HTTPS address.
/// Windows ends its processes together with the server or this object, whichever goes first.
/// </summary>
internal sealed class OpenTunnel : IDisposable
{
	private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(15);
	// The first start waits for a certificate.
	private static readonly TimeSpan RouteTimeout = TimeSpan.FromMinutes(10);
	private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);
	private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(1);

	private readonly string _exe;
	private readonly string _directory;
	private readonly string _profile;
	private readonly int _port;
	private readonly Lock _gate = new();
	private readonly CancellationTokenSource _stop = new();
	private nint _job;
	private volatile string? _tunnelId;
	private volatile string _state = "starting";

	/// <param name="directory">Holds the tunnel's keys. Losing it means a new invite.</param>
	internal OpenTunnel(string exe, string directory, int port)
	{
		_exe = exe;
		_directory = Directory.CreateDirectory(directory).FullName;
		_port = port;
		_profile = ReadProfile(directory);
		_job = CreateJob();
		_ = Run(_stop.Token);
	}

	/// <summary>The ID in the public address, or null while players cannot connect.</summary>
	public string? TunnelId => _tunnelId;

	/// <summary>Why there is no address yet.</summary>
	public string State => _state;

	public void Dispose()
	{
		lock (_gate)
		{
			if (_job == 0)
				return;
			_stop.Cancel();
			CloseHandle(_job);
			_job = 0;
			_tunnelId = null;
			_state = "stopped";
		}
	}

	/// <summary>The control pipe is shared by the whole computer, so each server needs its own name.</summary>
	private static string ReadProfile(string directory)
	{
		string path = Path.Combine(directory, "profile");
		if (File.Exists(path))
			return File.ReadAllText(path).Trim();
		string profile = $"glutenic-{Guid.NewGuid():N}"[..17];
		File.WriteAllText(path, profile);
		return profile;
	}

	private async Task Run(CancellationToken stop)
	{
		var delay = TimeSpan.FromSeconds(1);
		while (!stop.IsCancellationRequested)
		{
			try
			{
				await RunOnce(() => delay = TimeSpan.FromSeconds(1), stop);
			}
			catch (Exception) when (stop.IsCancellationRequested)
			{
				return;
			}
			catch (Exception ex)
			{
				Report(null, ex is OperationCanceledException or TimeoutException ? "OpenTunnel did not respond" : ex.Message);
			}
			await Task.Delay(delay, CancellationToken.None);
			delay = delay * 2 < MaxRetryDelay ? delay * 2 : MaxRetryDelay;
		}
	}

	private async Task RunOnce(Action connected, CancellationToken stop)
	{
		using var serve = Start(redirectOutput: false, "serve");
		var error = LastLine(serve.StandardError);
		try
		{
			// "route add" would start its own background process if this one is not ready.
			var deadline = Stopwatch.StartNew();
			while (await Ask(stop) == null)
			{
				if (serve.HasExited)
					throw new InvalidOperationException(await error ?? "OpenTunnel stopped");
				if (deadline.Elapsed > StartTimeout)
					throw new TimeoutException();
				await Task.Delay(100, stop);
			}
			string id = await AddRoute(stop);
			while (true)
			{
				if (serve.HasExited)
					throw new InvalidOperationException(await error ?? "OpenTunnel stopped");
				var (state, problem) = await Ask(stop) ?? throw new TimeoutException();
				if (state == "stopped")
					throw new InvalidOperationException(problem ?? "OpenTunnel stopped the tunnel");
				if (state == "connected")
					connected();
				Report(state == "connected" ? id : null, problem ?? state);
				await Task.Delay(_tunnelId == null ? TimeSpan.FromMilliseconds(500) : CheckInterval, stop);
			}
		}
		finally
		{
			_tunnelId = null;
			try { serve.Kill(); }
			catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
		}
	}

	/// <summary>Point the fixed route name at our port, creating the tunnel the first time.</summary>
	private async Task<string> AddRoute(CancellationToken stop)
	{
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
		timeout.CancelAfter(RouteTimeout);
		using var add = Start(redirectOutput: true, "route", "add", $"127.0.0.1:{_port}", "--name", "g");
		try
		{
			var error = LastLine(add.StandardError);
			string? url = await LastLine(add.StandardOutput).WaitAsync(timeout.Token);
			await add.WaitForExitAsync(timeout.Token);
			if (add.ExitCode != 0)
				throw new InvalidOperationException(await error ?? "OpenTunnel could not create the address");
			return ParseId(url) ?? throw new InvalidOperationException("OpenTunnel returned an unexpected address");
		}
		finally
		{
			if (!add.HasExited)
				add.Kill();
		}
	}

	/// <summary>The ID in https://g.ID.opentunnel.xyz, or null.</summary>
	internal static string? ParseId(string? url) =>
		url?.Trim().Split('.') is ["https://g", { Length: 12 } id, "opentunnel", "xyz"] ? id : null;

	private void Report(string? id, string state)
	{
		lock (_gate)
		{
			if (_job == 0 || (_tunnelId == id && _state == state))
				return;
			_tunnelId = id;
			_state = state;
			// The address identifies the server, so it stays out of the log.
			Console.WriteLine(id != null ? "[Tunnel] ready" : $"[Tunnel] not ready: {state}");
		}
	}

	private Process Start(bool redirectOutput, params string[] arguments)
	{
		var info = new ProcessStartInfo(_exe, ["--profile", _profile, .. arguments])
		{
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardOutput = redirectOutput,
			RedirectStandardError = true,
		};
		foreach (string name in (string[])["DATA", "CONFIG", "STATE"])
			info.Environment[$"XDG_{name}_HOME"] = Path.Combine(_directory, name.ToLowerInvariant());
		info.Environment["XDG_RUNTIME_DIR"] = Path.Combine(_directory, "run");
		// Its log contains the visitors' IP addresses.
		info.Environment["RUST_LOG"] = "off";
		lock (_gate)
		{
			if (_job == 0)
				throw new OperationCanceledException();
			var process = Process.Start(info)!;
			if (!AssignProcessToJobObject(_job, process.Handle))
			{
				process.Kill();
				throw new Win32Exception();
			}
			return process;
		}
	}

	private static async Task<string?> LastLine(StreamReader reader)
	{
		string? last = null;
		while (await reader.ReadLineAsync() is { } line)
			if (line.Trim() is { Length: > 0 } text)
				last = text.Length > 300 ? text[..300] : text;
		return last;
	}

	/// <summary>Ask the running process for its state, or return null if it does not answer.</summary>
	private async Task<(string State, string? Problem)?> Ask(CancellationToken stop)
	{
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
		timeout.CancelAfter(TimeSpan.FromSeconds(3));
		try
		{
			await using var pipe = new NamedPipeClientStream(".", $"opentunnel-{_profile}", PipeDirection.InOut, PipeOptions.Asynchronous);
			await pipe.ConnectAsync(timeout.Token);
			await pipe.WriteAsync("{\"command\":\"status\"}\n"u8.ToArray(), timeout.Token);
			using var reader = new StreamReader(pipe);
			return await reader.ReadLineAsync(timeout.Token) is { } line ? ParseStatus(line) : null;
		}
		catch (Exception ex) when (!stop.IsCancellationRequested
			&& ex is IOException or OperationCanceledException or UnauthorizedAccessException)
		{
			return null;
		}
	}

	internal static (string State, string? Problem) ParseStatus(string json)
	{
		using var document = JsonDocument.Parse(json);
		var status = document.RootElement.GetProperty("status");
		string state = status.GetProperty("phase").GetString()!;
		var source = status;
		if (state == "running" && status.TryGetProperty("tunnel", out var tunnel) && tunnel.ValueKind == JsonValueKind.Object)
			(state, source) = (tunnel.GetProperty("state").GetString()!, tunnel);
		string? problem = state != "connected" && source.TryGetProperty("last_error", out var error) ? error.GetString() : null;
		return (state, problem);
	}

	/// <summary>A group of processes that Windows ends when its last handle closes, even after a crash.</summary>
	private static nint CreateJob()
	{
		nint job = CreateJobObjectW(0, 0);
		if (job == 0)
			throw new Win32Exception();
		// JOBOBJECT_EXTENDED_LIMIT_INFORMATION with LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE.
		var limits = new byte[144];
		BitConverter.TryWriteBytes(limits.AsSpan(16), 0x2000);
		if (SetInformationJobObject(job, 9, limits, limits.Length))
			return job;
		CloseHandle(job);
		throw new Win32Exception();
	}

	[DllImport("kernel32", SetLastError = true, ExactSpelling = true)]
	private static extern nint CreateJobObjectW(nint attributes, nint name);

	[DllImport("kernel32", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool SetInformationJobObject(nint job, int kind, byte[] information, int length);

	[DllImport("kernel32", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool AssignProcessToJobObject(nint job, nint process);

	[DllImport("kernel32")]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool CloseHandle(nint handle);
}
