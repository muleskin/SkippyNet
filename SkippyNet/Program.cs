// SkippyNet: a Skippy voice companion (fan project).
//
//   Skippy [serve]                       brain: web app + conversation loop
//   Skippy agent                         desktop agent: alerts + music, see Agent.cs
//   Skippy rag-serve                     RAG retrieval service
//   Skippy rag-ingest --books D --out D  build the RAG index from your own PDFs
//   Skippy gen-bridges                   render the filler phrases
//
// Configuration: environment variables or skippy.env next to the exe (see README.md).
using SkippyNet;

// Settings file (skippy.env next to the exe) — how the Windows service gets its configuration.
var envFile = HostSetup.LoadEnvFile();
if (envFile != null) Console.WriteLine($"settings: {envFile}");

var cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "serve";
var rest = args.Skip(1).ToArray();

switch (cmd)
{
    case "serve":
    case "brain":
        await BrainServer.RunAsync();
        return 0;
    case "agent":
#if WINDOWS
        return Agent.Run();
#else
        Console.Error.WriteLine("The desktop agent is Windows-only; on Linux the Skippy page rings alerts and plays music.");
        return 2;
#endif
    case "rag-serve":
        await RagServer.RunAsync();
        return 0;
    case "rag-ingest":
        return await RagIngest.RunAsync(rest);
    case "gen-bridges":
        return await BridgeGen.RunAsync(rest);
    case "-h":
    case "--help":
    case "help":
        Console.WriteLine("""
            SkippyNet - a Skippy voice companion (fan project)

              Skippy [serve]                        run the brain (web app) on :PORT (default 8080)
              Skippy agent                          tray app: rings timers and plays music (start at logon)
              Skippy rag-serve                      run the RAG retrieval service on :RAG_PORT (default 8771)
              Skippy rag-ingest --books DIR --out DIR   build a RAG index from PDFs you own
              Skippy gen-bridges [--voice URL] [--out DIR]   render bridge filler WAVs via the voice server

            Configuration is via environment variables — see README.md.
            """);
        return 0;
    default:
        Console.Error.WriteLine($"unknown command '{args[0]}' (try --help)");
        return 2;
}
