using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using HPD.Environment.Sandboxing.Network;

// Listens inside the sandbox and carries every connection out over this program's input and output. It has no rights of its own and decides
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
