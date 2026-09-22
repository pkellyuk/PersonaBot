using Avalonia;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Automaton.Core.Services;
using Automaton.UI.Services;

namespace Automaton.Desktop;

sealed class Program
{
    [DllImport("kernel32.dll")]
    private static extern bool AllocConsole();

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        // AllocConsole(); // Attach console for debugging
        // Console.WriteLine("[DEBUG] Console attached");
        RegisterGlobalExceptionHandlers();

        try
        {
            BuildAvaloniaApp()
                .StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            ReportFatalException("Fatal exception on main thread", ex);

            // The process ends here. Let the syslog sender get the report out first.
            var flushed = AutomatonDebug.Flush(TimeSpan.FromSeconds(3));
            Console.Error.WriteLine($"Syslog flushed before exit: {flushed}");
            return;
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    // Registered here rather than in App, and before Avalonia starts, so a fault
    // during startup is still reported. App used to register the same two events
    // a second time, which produced two crash dialogs for every one fault.
    private static void RegisterGlobalExceptionHandlers()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
        {
            if (eventArgs.ExceptionObject is Exception exception)
            {
                ReportFatalException("Unhandled exception", exception);
            }
            else
            {
                ReportMessage($"Unhandled non-exception object: {eventArgs.ExceptionObject}");
            }
        };

        // A task faulted with nobody awaiting it. Worth surfacing - it is how the
        // remote memory lookup failure showed up - but the process is not dying,
        // so it is reported rather than treated as fatal.
        TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
        {
            AppErrorReporter.Report("Unobserved task exception", eventArgs.Exception);
            ReportMessage($"Unobserved task exception:{Environment.NewLine}{eventArgs.Exception}");
            eventArgs.SetObserved();
        };
    }

    private static void ReportFatalException(string title, Exception exception)
    {
        AppErrorReporter.Report(title, exception);
        ReportMessage($"{title}:{Environment.NewLine}{exception}");
    }

    private static void ReportMessage(string message)
    {
        Console.Error.WriteLine();
        Console.Error.WriteLine("========================================");
        Console.Error.WriteLine(message);
        Console.Error.WriteLine("========================================");

        // Nothing here may block. This runs on whatever thread raised the
        // exception, and for an unobserved task exception that is the FINALIZER
        // thread: a Console.ReadLine() waiting on a terminal nobody is watching
        // stopped finalization process-wide and froze the whole app until a
        // newline happened to arrive. AppErrorReporter.Report has already raised
        // the event the UI shows its crash dialog from, and that is not blocking.
    }
}
