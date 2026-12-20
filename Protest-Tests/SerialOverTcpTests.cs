using System.IO.Ports;
using System.Net;
using System.Net.Sockets;
using Protest.Protocols;
using Protest.Tools;

namespace Protest.Tests;

//Serial over TCP: raw passes the bytes as they are, RFC 2217 negotiates telnet's options and sends the port's settings once the server
//agrees to the COM-PORT-OPTION.
public class SerialOverTcpTests {
    private const byte IAC = 255, DONT = 254, DO = 253, WONT = 252, WILL = 251, SB = 250, SE = 240;
    private const byte BINARY = 0, ECHO = 1, SGA = 3, TERMINAL_TYPE = 24, NAWS = 31, COM_PORT = 44;

    private static readonly SerialCom.LineSettings SETTINGS_115200_8N1 = new SerialCom.LineSettings(115200, 8, Parity.None, StopBits.One, Handshake.None);

    private static (SerialCom.Rfc2217 telnet, MemoryStream sent) Negotiation(SerialCom.LineSettings settings) {
        MemoryStream sent = new MemoryStream();
        SerialCom.Rfc2217 telnet = new SerialCom.Rfc2217(sent, new Lock(), settings);
        telnet.Start();
        sent.SetLength(0);
        return (telnet, sent);
    }

    //What the filter leaves of what the server sent.
    private static byte[] Receive(SerialCom.Rfc2217 telnet, params byte[] bytes) {
        byte[] buffer = bytes.ToArray();
        int count = telnet.Filter(buffer, buffer.Length);
        return buffer[..count];
    }

    private static byte[] Sub(byte command, params byte[] value) => [IAC, SB, COM_PORT, command, ..value, IAC, SE];

    [Test]
    public void StartOffersBinaryAndTheComPortOption() {
        MemoryStream sent = new MemoryStream();
        new SerialCom.Rfc2217(sent, new Lock(), SETTINGS_115200_8N1).Start();

        Assert.That(sent.ToArray(), Is.EqualTo(new byte[] {
            IAC, WILL, BINARY, IAC, DO, BINARY, IAC, WILL, SGA, IAC, DO, SGA, IAC, WILL, COM_PORT
        }));
    }

    [Test]
    public void TheSettingsGoOnceTheServerAgrees() {
        (SerialCom.Rfc2217 telnet, MemoryStream sent) = Negotiation(SETTINGS_115200_8N1);
        Assert.That(telnet.Agreed, Is.False);

        Assert.That(Receive(telnet, IAC, DO, COM_PORT), Is.Empty);

        byte[] expected = [
            ..Sub(1, 0x00, 0x01, 0xC2, 0x00), //115200
            ..Sub(2, 8),
            ..Sub(3, 1),                      //none
            ..Sub(4, 1),
            ..Sub(5, 1),                      //no flow control
            ..Sub(10, 0),
            ..Sub(11, 0)
        ];

        Assert.Multiple(() => {
            Assert.That(telnet.Agreed, Is.True);
            Assert.That(sent.ToArray(), Is.EqualTo(expected), "an answer to the offer is not answered, the settings follow it");
        });

        //a repeated agreement is not answered again
        sent.SetLength(0);
        Receive(telnet, IAC, DO, COM_PORT);
        Assert.That(sent.ToArray(), Is.Empty);
    }

    [Test]
    public void SettingsAreEncodedAsRfc2217Says() {
        SerialCom.LineSettings settings = new SerialCom.LineSettings(9600, 7, Parity.Even, StopBits.Two, Handshake.RequestToSend);
        byte[] commands = new SerialCom.Rfc2217(Stream.Null, new Lock(), settings).SettingsCommands();

        byte[] expected = [
            ..Sub(1, 0x00, 0x00, 0x25, 0x80), //9600
            ..Sub(2, 7),
            ..Sub(3, 3),                      //even
            ..Sub(4, 2),
            ..Sub(5, 3),                      //hardware
            ..Sub(10, 0),
            ..Sub(11, 0)
        ];

        Assert.That(commands, Is.EqualTo(expected));
    }

    [Test]
    public void IacInASettingIsDoubled() {
        SerialCom.LineSettings settings = SETTINGS_115200_8N1 with { BaudRate = 0x00FF00FF };
        byte[] commands = new SerialCom.Rfc2217(Stream.Null, new Lock(), settings).SettingsCommands();

        Assert.That(commands[..10], Is.EqualTo(new byte[] { IAC, SB, COM_PORT, 1, 0x00, IAC, IAC, 0x00, IAC, IAC }));
    }

    [Test]
    public void TheServerMayRefuseTheComPortOption() {
        (SerialCom.Rfc2217 telnet, MemoryStream sent) = Negotiation(SETTINGS_115200_8N1);
        byte[] data = Receive(telnet, IAC, DONT, COM_PORT, (byte)'o', (byte)'k');

        Assert.Multiple(() => {
            Assert.That(data, Is.EqualTo("ok"u8.ToArray()));
            Assert.That(telnet.Agreed, Is.False);
            Assert.That(sent.ToArray(), Is.Empty, "a refusal of an offer is not answered");
        });
    }

    [Test]
    public void OtherOptionsAreRefused() {
        (SerialCom.Rfc2217 telnet, MemoryStream sent) = Negotiation(SETTINGS_115200_8N1);
        Receive(telnet, IAC, DO, NAWS, IAC, WILL, TERMINAL_TYPE, IAC, WILL, ECHO);

        Assert.That(sent.ToArray(), Is.EqualTo(new byte[] { IAC, WONT, NAWS, IAC, DONT, TERMINAL_TYPE, IAC, DO, ECHO }));
    }

    [Test]
    public void SubnegotiationsAreTakenOutWithAnEscapedIacInThem() {
        (SerialCom.Rfc2217 telnet, _) = Negotiation(SETTINGS_115200_8N1);

        //the server's SET-BAUDRATE answer, whose value holds IAC IAC followed by the byte of SE
        byte[] data = Receive(telnet, (byte)'a', IAC, SB, COM_PORT, 101, 0x00, IAC, IAC, SE, 0x00, IAC, SE, (byte)'b', IAC, IAC, (byte)'c');

        Assert.That(data, Is.EqualTo(new byte[] { (byte)'a', (byte)'b', IAC, (byte)'c' }));
    }

    [Test]
    public void SequencesSplitBetweenReadsWaitForTheRest() {
        (SerialCom.Rfc2217 telnet, MemoryStream sent) = Negotiation(SETTINGS_115200_8N1);

        Assert.Multiple(() => {
            Assert.That(Receive(telnet, (byte)'x', IAC), Is.EqualTo("x"u8.ToArray()));
            Assert.That(Receive(telnet, DO), Is.Empty);
            Assert.That(Receive(telnet, NAWS, IAC, SB, COM_PORT), Is.Empty);
            Assert.That(Receive(telnet, 107, 0x30), Is.Empty);
            Assert.That(Receive(telnet, IAC, SE, (byte)'y'), Is.EqualTo("y"u8.ToArray()));
            Assert.That(sent.ToArray(), Is.EqualTo(new byte[] { IAC, WONT, NAWS }));
        });
    }

    [Test]
    public void CrNulIsACarriageReturnUntilTheServerSendsBinary() {
        (SerialCom.Rfc2217 telnet, _) = Negotiation(SETTINGS_115200_8N1);

        Assert.Multiple(() => {
            Assert.That(Receive(telnet, (byte)'a', 13, 0, (byte)'b', 13), Is.EqualTo(new byte[] { (byte)'a', 13, (byte)'b', 13 }));
            Assert.That(Receive(telnet, 0, 10), Is.EqualTo(new byte[] { 10 }), "a NUL after a CR that ended the last read");
        });

        Receive(telnet, IAC, WILL, BINARY);
        Assert.That(Receive(telnet, 13, 0), Is.EqualTo(new byte[] { 13, 0 }));
    }

    [Test]
    public void WhatIsTypedEscapesIacAndPadsCrUntilBinary() {
        (SerialCom.Rfc2217 telnet, MemoryStream sent) = Negotiation(SETTINGS_115200_8N1);

        telnet.Send([(byte)'a', IAC, 13, 13, 10]);
        Assert.That(sent.ToArray(), Is.EqualTo(new byte[] { (byte)'a', IAC, IAC, 13, 0, 13, 10 }));

        Receive(telnet, IAC, DO, BINARY);
        sent.SetLength(0);

        telnet.Send([13, IAC]);
        Assert.That(sent.ToArray(), Is.EqualTo(new byte[] { 13, IAC, IAC }));
    }

    [TestCase(null, false)]
    [TestCase("", false)]
    [TestCase("raw", false)]
    [TestCase("something", false)]
    [TestCase("rfc2217", true)]
    [TestCase("RFC2217", true)]
    [TestCase("telnet", true)]
    public void ModesDefaultToRaw(string? value, bool rfc2217) =>
        Assert.That(SerialCom.ParseTcpMode(value!), Is.EqualTo(rfc2217 ? SerialCom.TcpMode.Rfc2217 : SerialCom.TcpMode.Raw));

    [Test]
    public void TargetsNameTheAddressAndSettings() {
        Assert.Multiple(() => {
            Assert.That(SerialCom.TcpTarget("10.0.0.5", 4001, SerialCom.TcpMode.Raw, SETTINGS_115200_8N1), Is.EqualTo("serial over TCP 10.0.0.5:4001 (raw)"));
            Assert.That(SerialCom.TcpTarget("fe80::1", 2001, SerialCom.TcpMode.Rfc2217, SETTINGS_115200_8N1), Is.EqualTo("serial over TCP [fe80::1]:2001 (RFC 2217, 115200,8N1)"));
        });
    }

    [TestCase("", 4001, 9600, 8, "No host")]
    [TestCase("10.0.0.5", 0, 9600, 8, "port")]
    [TestCase("10.0.0.5", 65536, 9600, 8, "port")]
    [TestCase("10.0.0.5", 4001, 0, 8, "baud")]
    [TestCase("10.0.0.5", 4001, 9600, 9, "Data bits")]
    public void InvalidSettingsAreRefused(string host, int port, int baudRate, int dataBits, string error) =>
        Assert.That(SerialCom.CheckTcp(host, port, SETTINGS_115200_8N1 with { BaudRate = baudRate, DataBits = dataBits }), Does.Contain(error));

    [Test]
    public void ValidSettingsPass() =>
        Assert.That(SerialCom.CheckTcp("10.0.0.5", 4001, SETTINGS_115200_8N1), Is.Null);

    //Reads from the server's side until count bytes came, or the time is up.
    private static async Task<byte[]> ReadAtLeastAsync(NetworkStream stream, int count) {
        byte[] buffer = new byte[count];
        using CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await stream.ReadExactlyAsync(buffer, timeout.Token);
        return buffer;
    }

    //Reads the channel's output through its filter until something is left.
    private static async Task<byte[]> ReadChannelAsync(RemoteSession.Channel channel) {
        byte[] buffer = new byte[4096];
        using CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true) {
            int count = await channel.Output.ReadAsync(buffer, timeout.Token);
            if (count == 0) return [];
            if (channel.Filter is not null) count = channel.Filter(buffer, count);
            if (count > 0) return buffer[..count];
        }
    }

    [Test]
    public async Task RawSendsNothingOfItsOwnAndPassesBytesAsTheyAre() {
        using TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        Task<TcpClient> accept = listener.AcceptTcpClientAsync();
        RemoteSession.Channel channel = await SerialCom.ConnectTcpAsync("127.0.0.1", port, SerialCom.TcpMode.Raw, SETTINGS_115200_8N1);
        try {
            using TcpClient server = await accept;
            NetworkStream stream = server.GetStream();

            await channel.Write(new byte[] { IAC, 13, (byte)'a' });
            Assert.That(await ReadAtLeastAsync(stream, 3), Is.EqualTo(new byte[] { IAC, 13, (byte)'a' }), "nothing before what was typed, and nothing changed in it");

            await stream.WriteAsync(new byte[] { IAC, DO, COM_PORT, (byte)'z' });
            Assert.That(await ReadChannelAsync(channel), Is.EqualTo(new byte[] { IAC, DO, COM_PORT, (byte)'z' }));
        }
        finally {
            channel.Close();
        }
    }

    [Test]
    public async Task Rfc2217NegotiatesWithAServer() {
        using TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        Task<TcpClient> accept = listener.AcceptTcpClientAsync();
        RemoteSession.Channel channel = await SerialCom.ConnectTcpAsync("127.0.0.1", port, SerialCom.TcpMode.Rfc2217, SETTINGS_115200_8N1);
        try {
            using TcpClient server = await accept;
            NetworkStream stream = server.GetStream();

            byte[] offer = await ReadAtLeastAsync(stream, 15);
            Assert.That(offer[^3..], Is.EqualTo(new byte[] { IAC, WILL, COM_PORT }));

            //the server agrees, and sends the console's banner in the same packet
            await stream.WriteAsync(new byte[] { IAC, DO, COM_PORT, IAC, WILL, BINARY, IAC, DO, BINARY, (byte)'>', (byte)' ' });
            Assert.That(await ReadChannelAsync(channel), Is.EqualTo("> "u8.ToArray()));

            byte[] settings = new SerialCom.Rfc2217(Stream.Null, new Lock(), SETTINGS_115200_8N1).SettingsCommands();
            Assert.That(await ReadAtLeastAsync(stream, settings.Length), Is.EqualTo(settings));

            await channel.Write(new byte[] { 13 });
            Assert.That(await ReadAtLeastAsync(stream, 1), Is.EqualTo(new byte[] { 13 }), "binary, so a CR goes as it is");
        }
        finally {
            channel.Close();
        }
    }

    [Test]
    public void ConnectionsThatAreRefusedFail() {
        using TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        Assert.That(async () => await SerialCom.ConnectTcpAsync("127.0.0.1", port, SerialCom.TcpMode.Raw, SETTINGS_115200_8N1),
            Throws.InstanceOf<SocketException>());
    }
}
