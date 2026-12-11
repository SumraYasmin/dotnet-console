using DotnetConsole;
using DotnetConsole.Host;

// dotnet-console.dll runs in two modes:
//
//   1. Launcher (what `dotnet console` starts): finds the project, builds it, then starts
//      mode 2 in a child process that uses the *app's* deps.json and runtimeconfig.json,
//      exactly like `dotnet ef` does. That way the app's own package versions are loaded.
//
//   2. Host (`__host`): boots the app's Program.cs without running the web server,
//      and runs the C# prompt against its services.

if (args.Length > 0 && args[0] == HostEntry.Verb)
{
    return await IsolatedEntry.RunAsync(args[1..]);
}

return Launcher.Run(args);
