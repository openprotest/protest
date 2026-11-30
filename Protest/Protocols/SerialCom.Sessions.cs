using System.IO.Ports;
using Protest.Tools;

namespace Protest.Protocols;

//The serial console for A.R.E.S.: a session on a port of the Pro-test server, or one command in a short one.
internal static partial class SerialCom {

    internal static Parity ParseParity(string value) => value?.ToLowerInvariant() switch {
        "odd"   => Parity.Odd,
        "even"  => Parity.Even,
        "mark"  => Parity.Mark,
        "space" => Parity.Space,
        _       => Parity.None
    };

    internal static StopBits ParseStopBits(int value) => value == 2 ? StopBits.Two : StopBits.One;

    internal static Handshake ParseFlowControl(string value) => value == "hardware" ? Handshake.RequestToSend : Handshake.None;

    internal static RemoteSession.Session Open(string portName, int baudRate, int dataBits, string parity, int stopBits, string flowControl, string owner) {
        RemoteSession.EnsureRoom(owner);

        Parity parsedParity = ParseParity(parity);
        StopBits parsedStopBits = ParseStopBits(stopBits);
        SerialPort port = new SerialPort(portName, baudRate, parsedParity, dataBits, parsedStopBits) {
            Handshake    = ParseFlowControl(flowControl),
            WriteTimeout = 5000
        };

        string settings = $"{baudRate},{dataBits}{parsedParity.ToString()[0]}{(parsedStopBits == StopBits.Two ? 2 : 1)}";
        string target = $"serial port {portName} ({settings})";

        try {
            port.Open();
        }
        catch (Exception ex) {
            port.Dispose();
            RemoteSession.LogFailure(RemoteSession.AresOrigin(owner), target, ex);
            throw;
        }

        RemoteSession.Channel channel = new RemoteSession.Channel {
            Output = port.BaseStream,
            Write  = async bytes => {
                await port.BaseStream.WriteAsync(bytes);
                await port.BaseStream.FlushAsync();
            },
            Close  = () => {
                try { port.Close(); } catch { }
                port.Dispose();
            }
        };

        return RemoteSession.Open("serial", target, owner, channel,
            SessionRecording.Start("serial", portName, baudRate, null, RemoteSession.AresOrigin(owner)));
    }
}
