using System.IO.Pipes;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace TaVmsHost;

// `TaVmsHost status` and `TaVmsHost restart <name>` talk to the running host through this pipe:
// with the whole stack under one Windows service, this is how a single process is looked at or
// restarted. One line in, the answer back, then the connection closes. The pipe's default ACL lets
// only administrators and the service's own account open it for writing. A manifest slot listens on
// its own pipe name (manifest names.controlPipe), so two slots never share a control endpoint.
internal sealed class ControlPipe(Supervisor supervisor, StackConfig config, ILogger<ControlPipe> log) : BackgroundService
{
  public const string DefaultPipeName = "TaVmsHost.control";
  private static readonly TimeSpan RestartStopTimeout = TimeSpan.FromSeconds(10);

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        await using var pipe = new NamedPipeServerStream(
          config.PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await pipe.WaitForConnectionAsync(stoppingToken);

        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        var command = (await reader.ReadLineAsync(stoppingToken))?.Trim() ?? "";
        await writer.WriteAsync(await HandleAsync(command));
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        return;
      }
      catch (Exception ex)
      {
        log.LogWarning("Control pipe: {Error}", ex.Message);
      }
    }
  }

  private async Task<string> HandleAsync(string command)
  {
    var parts = command.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    switch (parts)
    {
      case ["status"]:
        return string.Join(Environment.NewLine, supervisor.All.Select(p => p.Describe())) + Environment.NewLine;

      case ["ready"]:
        return supervisor.Ready ? "ready" + Environment.NewLine : "starting" + Environment.NewLine;

      case ["restart", var name]:
        var process = supervisor.Find(name);
        if (process is null) return $"error: no process named '{name}'{Environment.NewLine}";
        log.LogInformation("Restart of {Name} requested over the control pipe", process.Name);
        await process.RestartAsync(RestartStopTimeout);
        return $"restarting {process.Name}{Environment.NewLine}";

      default:
        return $"error: unknown command '{command}'{Environment.NewLine}";
    }
  }

  // The client side, run by `TaVmsHost status|restart|ready`.
  public static int Send(string pipeName, string command)
  {
    if (!TryQuery(pipeName, command, out var answer, connectTimeoutMs: 3000, out var error))
    {
      Console.Error.WriteLine(error ?? "TaVmsHost is not running (or this console is not elevated).");
      return 1;
    }
    Console.Write(answer);
    return answer.StartsWith("error:", StringComparison.Ordinal) ? 1 : 0;
  }

  // Non-printing query used while `TaVmsHost ready` waits for the supervisor.
  internal static int TryQuery(string pipeName, string command, out string answer)
  {
    return TryQuery(pipeName, command, out answer, connectTimeoutMs: 500, out _) ? 0 : 1;
  }

  private static bool TryQuery(
    string pipeName, string command, out string answer, int connectTimeoutMs, out string? error)
  {
    answer = "";
    error = null;
    using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
    try
    {
      pipe.Connect(connectTimeoutMs);
    }
    catch (TimeoutException)
    {
      error = "TaVmsHost is not running (or this console is not elevated).";
      return false;
    }
    catch (UnauthorizedAccessException)
    {
      error = "Access denied: run this from an elevated console.";
      return false;
    }
    catch (IOException ex)
    {
      error = $"TaVmsHost control pipe is not available: {ex.Message}";
      return false;
    }

    // The writer is done before the answer is read: disposed after the reader, it would flush into
    // a pipe the server has already closed.
    try
    {
      using (var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true))
      {
        writer.WriteLine(command);
      }
      using var reader = new StreamReader(pipe, Encoding.UTF8);
      answer = reader.ReadToEnd();
      return true;
    }
    catch (IOException ex)
    {
      error = $"TaVmsHost control pipe closed: {ex.Message}";
      return false;
    }
  }
}
