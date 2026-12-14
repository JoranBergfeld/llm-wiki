using System.CommandLine;
using Microsoft.Extensions.Hosting;
using Wiki.Core;
using Wiki.Dashboard;

namespace Wiki.Cli.Commands;

internal static class ServeCommand
{
    public static Command Build(Option<string?> vaultOption, Option<bool> jsonOption, TextWriter stdout, TextReader stdin)
    {
        var port = new Option<int>("--port") { Description = "Local HTTP port (default 0, allocated by the OS)" };
        var serve = new Command("serve", "Show the read-only vault dashboard on loopback") { port };
        serve.SetAction(CommandBinding.Bind(vaultOption, jsonOption, stdout, stdin, (options, ctx) =>
        {
            var vault = ctx.ResolveVault();
            var number = options.GetValue(port);
            if (number is < 0 or > 65535)
                throw new ValidationException("invalid-port", "--port must be between 0 and 65535");
            VaultLock.ResolveTimeout(options.GetValue<string?>(VaultLock.TimeoutOption),
                Environment.GetEnvironmentVariable(VaultLock.TimeoutEnv));
            return Run().GetAwaiter().GetResult();

            async Task<int> Run()
            {
                await using var app = DashboardServer.Build(vault, options, number);
                await app.StartAsync();
                var url = app.Urls.Single();
                if (ctx.Json) ctx.EmitOk(new Dictionary<string, string> { ["url"] = url });
                else ctx.Out.WriteLine($"Wiki dashboard: {url}");
                ctx.Out.Flush();
                await app.WaitForShutdownAsync();
                return 0;
            }
        }));
        return serve;
    }
}
