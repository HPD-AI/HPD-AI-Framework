using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using HPD.Environment.Sandboxing.Network;

// With a port: a connection from outside to it, which comes in over this program's input and goes back over its output. The first byte says that
// something answered.
if (args.Length == 1)
{
    var inside = new TcpClient { NoDelay = true };
    try
    {
        // Who listens answers at once. Where nobody does, Windows refuses in an AppContainer, but in a container it goes on trying for 21 seconds.
        if (!inside.ConnectAsync(IPAddress.Loopback, int.Parse(args[0])).Wait(1000))
        {
            Console.Error.WriteLine("Nobody listens there.");
            return 1;
        }
    }
    catch (AggregateException error)
    {
        Console.Error.WriteLine(error.InnerException?.Message);
        return 1;
    }

    var back = Console.OpenStandardOutput();
    back.WriteByte(1);
    back.Flush();
    var stream = inside.GetStream();
    new Thread(() =>
    {
        try
        {
            Carry(Console.OpenStandardInput(), stream);
            inside.Client.Shutdown(SocketShutdown.Send);
        }
        catch (Exception error) when (error is System.IO.IOException or SocketException or ObjectDisposedException)
        {
            // It has ended, and the other direction says so.
        }
    }) { IsBackground = true }.Start();
    try { Carry(stream, back); }
    catch (System.IO.IOException)
    {
        // Either side is gone, and with this program so is the connection.
    }

    return 0;
}

// Without one: listens inside the sandbox and carries every connection out over this program's input and output. It has no rights of its own and decides
// nothing: what a connection may reach is checked outside.
var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
listener.Listen(512);

var output = Console.OpenStandardOutput();
byte[] port = BitConverter.GetBytes(((IPEndPoint)listener.LocalEndPoint).Port);
output.Write(port, 0, port.Length);
output.Flush();

var carrier = new ConnectionCarrier(Console.OpenStandardInput(), output);
_ = Task.Run(async () =>
{
    while (true)
    {
        try { carrier.Add(await listener.AcceptAsync().ConfigureAwait(false)); }
        catch (SocketException)
        {
            // That one was gone before it was accepted.
            await Task.Delay(10).ConfigureAwait(false);
        }
    }
});
carrier.Run();
return 0;

static void Carry(System.IO.Stream from, System.IO.Stream to)
{
    byte[] buffer = new byte[65536];
    for (int read; (read = from.Read(buffer, 0, buffer.Length)) > 0;)
    {
        to.Write(buffer, 0, read);
        to.Flush();
    }
}
