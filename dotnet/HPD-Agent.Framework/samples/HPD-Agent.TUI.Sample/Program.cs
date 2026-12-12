using HPD.Agent.TUI.Sample.Modes;

var mode = args.Length == 0 ? "demo" : args[0].Trim().ToLowerInvariant();
var modeArgs = args.Length <= 1 ? [] : args[1..];

try
{
    switch (mode)
    {
        case "demo":
            await DemoMode.RunAsync(modeArgs);
            break;
        case "direct":
            await DirectMode.RunAsync(modeArgs);
            break;
        case "serve":
            await ServeMode.RunAsync(modeArgs);
            break;
        case "connect":
            await ConnectMode.RunAsync(modeArgs);
            break;
        case "help" or "-h" or "--help":
            PrintUsage();
            break;
        default:
            Console.Error.WriteLine($"Unknown mode: {mode}");
            PrintUsage();
            Environment.ExitCode = 2;
            break;
    }
}
catch (OptionException exception)
{
    Console.Error.WriteLine(exception.Message);
    PrintUsage();
    Environment.ExitCode = 2;
}

static void PrintUsage()
{
    Console.WriteLine("Usage:");
    Console.WriteLine("  dotnet run --project samples/HPD-Agent.TUI.Sample -f net10.0 -- demo");
    Console.WriteLine("  dotnet run --project samples/HPD-Agent.TUI.Sample -f net10.0 -- direct [--agent ID] [--session ID] [--thread ID] [--model ID]");
    Console.WriteLine("  dotnet run --project samples/HPD-Agent.TUI.Sample -f net10.0 -- serve [--urls http://localhost:5100]");
    Console.WriteLine("  dotnet run --project samples/HPD-Agent.TUI.Sample -f net10.0 -- connect <url> [--agent ID] [--session ID] [--thread ID] [--header Name=Value]...");
    Console.WriteLine();
    Console.WriteLine("  demo    a scripted model; no API key needed");
    Console.WriteLine("  direct  OpenRouter (set OPENROUTER_API_KEY); /model picks another provider");
    Console.WriteLine("  serve   hosts the demo agent and an OpenRouter agent 'assistant' over HTTP");
    Console.WriteLine("  connect the same chat app over a server's services; /model lists the server's providers");
}
