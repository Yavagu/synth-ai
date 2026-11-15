using System.IO.Pipes;
using Synth.Core;

// Chrome starts this process. Stdout is exclusively a binary protocol stream.
if (args.FirstOrDefault() != Protocol.Origin) return 1;
var session = Environment.GetEnvironmentVariable(Protocol.SessionVariable);
if (!Guid.TryParseExact(session, "N", out _)) return 1;

try
{
    using var client = new NamedPipeClientStream(".", Protocol.BrowserPipe(session),
        PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    await client.ConnectAsync(5000);
    using var input = Console.OpenStandardInput();
    using var output = Console.OpenStandardOutput();
    // Standard input can block synchronously on Windows. Start the two directions independently.
    var fromChrome = Task.Run(() => input.CopyToAsync(client));
    var toChrome = Task.Run(() => client.CopyToAsync(output));
    await await Task.WhenAny(fromChrome, toChrome);
    return 0;
}
catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
{
    return 2;
}
