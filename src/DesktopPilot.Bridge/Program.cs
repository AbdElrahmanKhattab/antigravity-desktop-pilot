using System.Text;
using DesktopPilot.Core.Mcp;

Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

if (args.Length < 1 || !int.TryParse(args[0], out int port))
{
    Console.Error.WriteLine("Usage: DesktopPilot.Bridge <port>");
    return 2;
}

var token = Environment.GetEnvironmentVariable("PILOT_BRIDGE_TOKEN") ?? "";
return await McpStdioBridgeClient.RunAsync(port, token);
