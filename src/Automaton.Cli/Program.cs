using System.Text;
using Automaton.Cli.Services;

namespace Automaton.Cli;

class Program
{
    static async Task Main(string[] args)
    {
        try
        {
            // Must happen before Application constructs any service that accesses
            // ConfigDatabase.Instance. Desktop retains Core's config.db default.
            CliDatabaseBootstrap.Configure();

            Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

            // Create and run application
            var app = new Application();
            await app.RunAsync(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            Environment.Exit(1);
        }
    }
}
