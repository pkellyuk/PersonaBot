using System.Linq.Expressions;
using System.Reflection;
using Terminal.Gui;

namespace Automaton.Cli.Testing;

// The backport retains Terminal.Gui's strong name and internal API. Tests
// bind its input seam without adding public toolkit APIs or signing the CLI.
internal sealed class NativeInputLoopHarness : IDisposable
{
    private static readonly Type LoopType = typeof(MainLoop).Assembly.GetType("Terminal.Gui.NetMainLoop", true)!;
    private static readonly Type PacketType = typeof(MainLoop).Assembly.GetType("Terminal.Gui.NetEvents+InputResult", true)!;
    private readonly object _loop;
    public IMainLoopDriver Driver { get; }
    public MainLoop Main { get; }
    public Task Worker => (Task)LoopType.GetField("InputTask", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_loop)!;
    public CancellationToken Token => ((CancellationTokenSource)LoopType.GetField("tokenSource", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_loop)!).Token;
    public NativeInputLoopHarness(Func<object?> read, Action<object> receive)
    {
        var nullable = typeof(Nullable<>).MakeGenericType(PacketType);
        var readerType = typeof(Func<>).MakeGenericType(nullable);
        var reader = Expression.Lambda(readerType, Expression.Convert(Expression.Invoke(Expression.Constant(read)), nullable)).Compile();
        _loop = Activator.CreateInstance(LoopType, BindingFlags.Instance | BindingFlags.NonPublic, null, [reader], null)!;
        Driver = (IMainLoopDriver)_loop;
        var handler = LoopType.GetField("ProcessInput")!;
        var parameter = Expression.Parameter(PacketType);
        handler.SetValue(_loop, Expression.Lambda(handler.FieldType, Expression.Invoke(Expression.Constant(receive), Expression.Convert(parameter, typeof(object))), parameter).Compile());
        Main = new MainLoop(Driver);
    }
    public void Dispose() => ((IDisposable)_loop).Dispose();
    public static object Packet(char value)
    {
        var packet = Activator.CreateInstance(PacketType)!;
        var kind = PacketType.GetField("EventType")!;
        kind.SetValue(packet, Enum.Parse(kind.FieldType, "Key"));
        PacketType.GetField("ConsoleKeyInfo")!.SetValue(packet, new ConsoleKeyInfo(value, ConsoleKey.A, false, false, false));
        return packet;
    }
    public static char Character(object packet) => ((ConsoleKeyInfo)PacketType.GetField("ConsoleKeyInfo")!.GetValue(packet)!).KeyChar;
}
