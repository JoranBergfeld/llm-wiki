// The process entry point is the ONE file allowed to touch the real console
// (issue #43). Everywhere else System.Console and AnsiConsole.Console are banned
// (BannedSymbols.txt, RS0030 as error): under `wiki mcp` stdio the process
// stdout carries JSON-RPC, so every command writes only to the TextWriter that
// App.Main is handed.
#pragma warning disable RS0030
using System;
using System.CommandLine;
using System.IO;
using System.Linq;
using Wiki.Cli;
using Wiki.Cli.Commands;
using Wiki.Core;
using Wiki.Json;
using Wiki.Mcp;

namespace Wiki;

public static class App
{
    // UTF-8, no BOM. One instance reused for stdin and stdout so there is
    // exactly one answer to "what encoding does this CLI speak".
    // encoderShouldEmitUTF8Identifier:false keeps a BOM off the front of the
    // --json envelope (strict JSON parsers reject it). throwOnInvalidBytes is
    // deliberately false on the READ side: stdin is the agent's hot path and
    // a decode exception there would surface as a bare io-error with no
    // useful code; malformed input instead lands as U+FFFD and gets rejected
    // by the frontmatter/scalar guards that already exist. (`source add`
    // takes the strict path - see SourceService.ReadTextFile.)
    private static readonly System.Text.UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    // Real process entrypoint delegates here.
    //
    // The console's encoding is NOT inherited (issue #6). On Windows the
    // standard streams default to the console code page, so a body piped in
    // on --stdin containing an accented name, a curly quote or CJK would be
    // decoded wrong and stored corrupted - the write succeeds and the damage
    // is silent and permanent - while the --json envelope on stdout would be
    // emitted in a non-UTF-8 encoding, which is a contract violation for
    // every consumer of it. The CLI is the only thing that writes to the
    // vault, so it is the thing that has to guarantee the encoding rather
    // than inherit whatever shell happened to invoke it.
    //
    // This lives in Main(string[]) and never in Main(string[], TextWriter,
    // TextReader): the in-proc test overload supplies its own streams and
    // must stay untouched, which is also what makes the process entrypoint
    // thin enough to reason about.
    public static int Main(string[] args)
    {
        // Best-effort, display only: makes a Windows console RENDER the UTF-8
        // bytes below correctly instead of as mojibake. The setter throws
        // when there is no attached console (redirected/service contexts), and
        // that failure is irrelevant to correctness - the explicit streams
        // below already carry the right bytes - so it is swallowed.
        try { System.Console.OutputEncoding = Utf8NoBom; } catch { }

        var (stdout, stdin) = OpenStandardStreams();
        using var _out = stdout;
        using var _in = stdin;
        try
        {
            // The raw streams under the UTF-8 reader/writer, for `wiki mcp`:
            // its JSON-RPC transport speaks bytes, and this file is the only
            // one allowed to reach the process's standard streams. Nothing
            // has been read from or written to either wrapper yet.
            return Main(args, stdout, stdin, new StdioStreams(stdin.BaseStream, stdout.BaseStream));
        }
        finally
        {
            stdout.Flush();
        }
    }

    // Correctness half of the encoding fix: explicit UTF-8 readers/writers
    // over the RAW standard streams, rather than Console.In/Console.Out and
    // whatever code page they inherited. Console.InputEncoding is deliberately
    // never set - its setter is the one that throws hardest on redirected
    // stdin, and wrapping the raw stream here makes it unnecessary.
    //
    // Public so a test can assert the encoding contract (UTF-8, no preamble)
    // directly; the in-proc Main overload takes its own streams and so can
    // never exercise this path.
    public static (StreamWriter Out, StreamReader In) OpenStandardStreams()
        => (new StreamWriter(System.Console.OpenStandardOutput(), Utf8NoBom) { AutoFlush = false },
            new StreamReader(System.Console.OpenStandardInput(), Utf8NoBom));

    public static int Main(string[] args, TextWriter stdout, TextReader stdin)
        => Main(args, stdout, stdin, InvocationOrigin.Cli);

    // The overload the MCP adapter calls (#37): identical to the one above,
    // plus how the call arrived. The origin is recorded on the audit line of
    // any mutation this invocation makes (issue #44). It is a typed parameter
    // on purpose: nothing in argv or the environment can set it, so a remote
    // client cannot pass itself off as a local CLI run.
    public static int Main(string[] args, TextWriter stdout, TextReader stdin, InvocationOrigin origin)
        => Run(args, stdout, stdin, origin, stdio: null);

    // With the raw standard streams, so `wiki mcp` can serve JSON-RPC over
    // them (issue #54). Only the process entry point above and the MCP test
    // seam call this; every other caller has no streams, so a nested
    // `wiki mcp` cannot start.
    public static int Main(string[] args, TextWriter stdout, TextReader stdin, StdioStreams stdio)
        => Run(args, stdout, stdin, InvocationOrigin.Cli, stdio);

    private static int Run(string[] args, TextWriter stdout, TextReader stdin, InvocationOrigin origin, StdioStreams? stdio)
    {
        var (root, jsonOption) = BuildRootCommand(stdout, stdin, origin, stdio);

        // Response files are OFF for the whole CLI (issue #43). System.CommandLine
        // expands `@file` tokens into that file's contents by default; once the
        // CLI is hosted in-process behind the MCP server, argv values can come
        // from a remote client, and expansion would let one make the server read
        // an arbitrary file and splice it into argv - `--vault` included. With
        // the replacer gone, `@anything` is always a literal value.
        var parserConfig = new ParserConfiguration { ResponseFileTokenReplacer = null };
        var parseResult = root.Parse(args, parserConfig);

        // Whether failures render as JSON or as Spectre (amendment P). Taken
        // from the parsed result when the parse succeeded; on a parse error
        // there is nothing trustworthy to read the option off, so fall back
        // to scanning argv directly - a user who typed --json still gets JSON
        // back even when what they typed was otherwise garbage.
        var json = parseResult.Errors.Count > 0 ? WantsJson(args) : parseResult.GetValue(jsonOption);

        // Risk #1: System.CommandLine's built-in parse-error handling (unknown
        // command, missing required argument, ...) prints usage text straight
        // to InvocationConfiguration.Output and returns 1 - it never produces
        // our JSON envelope. Intercept before invoking so garbage input still
        // yields {"ok":false,"errors":[{"code":"unknown-command",...}]}.
        if (parseResult.Errors.Count > 0)
        {
            var message = string.Join("; ", parseResult.Errors.Select(e => e.Message));
            var badCommand = args.Length > 0 ? args[0] : "";
            OutputMode.EmitFailure(stdout, json, new WikiError
            {
                Code = "unknown-command",
                Message = string.IsNullOrEmpty(message) ? $"unknown command '{badCommand}'" : message,
            });
            return 1;
        }

        try
        {
            // EnableDefaultExceptionHandler=false: let ValidationException /
            // StateConflictException / anything else propagate out of the
            // command action so the catch clauses below map them onto our
            // envelope + exit code contract, instead of System.CommandLine's
            // default handler swallowing them and printing its own text.
            var invocationConfig = new InvocationConfiguration
            {
                Output = stdout,
                Error = stdout,
                EnableDefaultExceptionHandler = false,
            };
            return parseResult.Invoke(invocationConfig);
        }
        catch (ValidationException vex)
        {
            OutputMode.EmitFailure(stdout, json, new WikiError { Code = vex.Code, Message = vex.Message, Path = vex.Path });
            return 1;
        }
        catch (StateConflictException scex)
        {
            OutputMode.EmitFailure(stdout, json, new WikiError { Code = scex.Code, Message = scex.Message, Path = scex.Path });
            return 3;
        }
        catch (VaultBusyException vbex)
        {
            OutputMode.EmitFailure(stdout, json, new WikiError { Code = VaultBusyException.Code, Message = vbex.Message, Path = vbex.Path });
            return VaultBusyException.ExitCode;
        }
        catch (RepairNeededException rnex)
        {
            OutputMode.EmitFailure(stdout, json, new WikiError { Code = RepairNeededException.Code, Message = rnex.Message, Path = rnex.Path });
            return RepairNeededException.ExitCode;
        }
        catch (AuditChainBrokenException acex)
        {
            OutputMode.EmitFailure(stdout, json, new WikiError { Code = AuditChainBrokenException.Code, Message = acex.Message, Path = acex.Path });
            return AuditChainBrokenException.ExitCode;
        }
        catch (Exception ex)
        {
            OutputMode.EmitFailure(stdout, json, new WikiError { Code = "io-error", Message = ex.Message });
            return 2;
        }
    }

    // The command tree App.Main parses against, with null streams. For
    // walking the tree (CommandClassificationTests enumerate it to prove every
    // command is classified read or mutate); never for invoking.
    public static RootCommand CommandTree() => BuildRootCommand(TextWriter.Null, TextReader.Null, InvocationOrigin.Cli, stdio: null).Root;

    // argv fallback for the parse-error path. Matches the bare flag and the
    // `--json=true` / `--json:true` forms System.CommandLine also accepts.
    private static bool WantsJson(string[] args)
    {
        foreach (var a in args)
        {
            if (a == "--json" || a.StartsWith("--json=", StringComparison.Ordinal) || a.StartsWith("--json:", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    // Builds the full command tree fresh on every call (cheap; System.CommandLine
    // objects aren't meant to be reused across parses with different in/out
    // streams). --vault and --json are Recursive so every subcommand - however
    // deep - inherits them without redeclaring anything.
    //
    // Extension point for later tasks: add more `root.Add(XCommand.Build(...))`
    // calls here as command groups land. Nothing else in this method needs to
    // change.
    private static (RootCommand Root, Option<bool> JsonOption) BuildRootCommand(TextWriter stdout, TextReader stdin, InvocationOrigin origin, StdioStreams? stdio)
    {
        var vaultOption = new Option<string?>("--vault")
        {
            Recursive = true,
            Description = "Path to the vault root (overrides WIKI_VAULT and directory auto-detection)",
        };
        var jsonOption = new Option<bool>("--json")
        {
            Recursive = true,
            Description = "Emit a machine-readable JSON envelope instead of human-readable output",
        };

        // Read by name in VaultLock.Step rather than threaded through every
        // command's Build signature.
        var lockTimeoutOption = new Option<string?>(VaultLock.TimeoutOption)
        {
            Recursive = true,
            Description = $"Seconds to wait for a busy vault before failing with vault-busy (overrides {VaultLock.TimeoutEnv}; default 10)",
        };

        var root = new WikiRootCommand("wiki - a CLI-maintained, LLM-legible knowledge base", origin)
        {
            vaultOption,
            jsonOption,
            lockTimeoutOption,
        };

        root.Add(InitCommand.Build(vaultOption, jsonOption, stdout, stdin));
        root.Add(PageCommand.Build(vaultOption, jsonOption, stdout, stdin));
        root.Add(ReindexCommand.Build(vaultOption, jsonOption, stdout, stdin));
        root.Add(SourceCommand.Build(vaultOption, jsonOption, stdout, stdin));
        root.Add(IngestCommand.Build(vaultOption, jsonOption, stdout, stdin));
        root.Add(SearchCommand.Build(vaultOption, jsonOption, stdout, stdin));
        root.Add(IndexCommand.Build(vaultOption, jsonOption, stdout, stdin));
        root.Add(IssuesCommand.Build(vaultOption, jsonOption, stdout, stdin));
        root.Add(LintCommand.Build(vaultOption, jsonOption, stdout, stdin));
        root.Add(ReviewCommand.Build(vaultOption, jsonOption, stdout, stdin));
        root.Add(SchemaCommand.Build(vaultOption, jsonOption, stdout, stdin));
        root.Add(CategoryCommand.Build(vaultOption, jsonOption, stdout, stdin));
        root.Add(EvalCommand.Build(vaultOption, jsonOption, stdout, stdin));
        root.Add(AuditCommand.Build(vaultOption, jsonOption, stdout, stdin));
        root.Add(LinksCommand.Build(vaultOption, jsonOption, stdout, stdin));
        root.Add(PersonaCommand.Build(vaultOption, jsonOption, stdout, stdin));
        root.Add(McpCommand.Build(vaultOption, jsonOption, stdout, stdin, stdio));
        root.Add(ServeCommand.Build(vaultOption, jsonOption, stdout, stdin));

        return (root, jsonOption);
    }
}
