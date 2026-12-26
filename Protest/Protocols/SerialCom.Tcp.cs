using System.Collections.Generic;
using System.IO;
using System.IO.Ports;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Protest.Http;
using Protest.Tools;

namespace Protest.Protocols;

//Serial over TCP: a serial port of a console server or a serial device server, such as ser2net, a Moxa NPort, a Digi or an Opengear,
//reached through the network. Raw passes the bytes as they are, and the server sets the port's speed and the rest. RFC 2217 is telnet
//with the COM-PORT-OPTION, which sets them from here. A server that refuses the option goes on as plain telnet, with its own settings.
internal static partial class SerialCom {
    internal enum TcpMode : byte { Raw, Rfc2217 }

    //The settings of a port, which RFC 2217 sends to the server.
    internal readonly record struct LineSettings(int BaudRate, int DataBits, Parity Parity, StopBits StopBits, Handshake FlowControl);

    private const int CONNECT_SECONDS = 10;
    private const int WRITE_TIMEOUT = 5000; //as a serial port's: a server that stops reading ends the session

    //Raw unless RFC 2217 is asked for: telnet's negotiation would reach a raw port's device as bytes.
    internal static TcpMode ParseTcpMode(string value) => value?.Trim().ToLowerInvariant() is "rfc2217" or "telnet" ? TcpMode.Rfc2217 : TcpMode.Raw;

    //Why a connection can not be opened with these, or null.
    internal static string CheckTcp(string host, int port, LineSettings settings) {
        if (String.IsNullOrWhiteSpace(host)) return "No host specified";
        if (port is < 1 or > 65535) return "The port must be between 1 and 65535";
        if (settings.BaudRate < 1) return "Invalid baud rate";
        if (settings.DataBits is < 5 or > 8) return "Data bits must be between 5 and 8";
        return null;
    }

    //How the logs and A.R.E.S. name a connection: serial over TCP 10.0.0.5:4001 (raw), or (RFC 2217, 9600,8N1).
    internal static string TcpTarget(string host, int port, TcpMode mode, LineSettings settings) {
        string address = host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
        return mode == TcpMode.Raw
            ? $"serial over TCP {address} (raw)"
            : $"serial over TCP {address} (RFC 2217, {settings.BaudRate},{settings.DataBits}{settings.Parity.ToString()[0]}{(settings.StopBits == StopBits.Two ? 2 : 1)})";
    }

    //A session of A.R.E.S. on a console server's port.
    internal static async Task<RemoteSession.Session> OpenTcpAsync(string host, int port, TcpMode mode, LineSettings settings, string owner) {
        RemoteSession.EnsureRoom(owner);

        string error = CheckTcp(host, port, settings);
        if (error is not null) throw new ArgumentException(error);

        host = host.Trim();
        string target = TcpTarget(host, port, mode, settings);

        RemoteSession.Channel channel;
        try {
            channel = await ConnectTcpAsync(host, port, mode, settings);
        }
        catch (Exception ex) {
            RemoteSession.LogFailure(RemoteSession.AresOrigin(owner), target, ex);
            throw;
        }

        return RemoteSession.Open("serial", target, owner, channel,
            SessionRecording.Start("serial", host, port, null, RemoteSession.AresOrigin(owner)));
    }

    //The RS-232 console window's connection to a console server's port: a session of the user's, which A.R.E.S. can find and use too.
    private static async Task RunTcpWindowAsync(HttpListenerContext ctx, WebSocket ws, string origin, string host, int port, TcpMode mode, LineSettings settings) {
        string error = CheckTcp(host, port, settings);
        if (error is not null) {
            await WebSocketHelper.WsWriteText(ws, $"{{\"error\":\"{Protest.Data.EscapeJsonText(error)}\"}}");
            return;
        }

        host = host.Trim();
        string target = TcpTarget(host, port, mode, settings);

        RemoteSession.Channel channel;
        try {
            channel = await ConnectTcpAsync(host, port, mode, settings);
        }
        catch (Exception ex) when (ex is SocketException or IOException or System.TimeoutException or ArgumentException) {
            RemoteSession.LogFailure(origin, target, ex);
            await WebSocketHelper.WsWriteText(ws, $"{{\"error\":\"{Protest.Data.EscapeJsonText(ex.Message)}\"}}");
            return;
        }

        Logger.Action(origin, "Remote-access", $"Open {target}");
        try {
            SessionRecording recording = SessionRecording.Start("serial", host, port, null, origin);
            await RemoteSession.RunWindowAsync(ctx, ws, "serial", target, origin, channel, recording);
        }
        finally {
            Logger.Action(origin, "Remote-access", $"Close {target}");
        }
    }

    //Connects, and returns the session's channel: for RFC 2217, with telnet's negotiation answered, and the settings sent once the
    //server agrees to them.
    internal static async Task<RemoteSession.Channel> ConnectTcpAsync(string host, int port, TcpMode mode, LineSettings settings) {
        TcpClient client = new TcpClient { NoDelay = true }; //a console sends each key as it is typed
        try {
            using CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(CONNECT_SECONDS));
            await client.ConnectAsync(host, port, timeout.Token);
        }
        catch (OperationCanceledException) {
            client.Dispose();
            throw new System.TimeoutException($"{host}:{port} did not answer in {CONNECT_SECONDS} seconds");
        }
        catch {
            client.Dispose();
            throw;
        }

        NetworkStream stream = client.GetStream();
        stream.WriteTimeout = WRITE_TIMEOUT;
        Lock writeLock = new Lock();

        if (mode == TcpMode.Raw) {
            return new RemoteSession.Channel {
                Output = stream,
                Write  = bytes => {
                    lock (writeLock) {
                        stream.Write(bytes.Span);
                    }
                    return Task.CompletedTask;
                },
                Close  = client.Close
            };
        }

        Rfc2217 telnet = new Rfc2217(stream, writeLock, settings);
        try {
            telnet.Start();
        }
        catch {
            client.Dispose();
            throw;
        }

        return new RemoteSession.Channel {
            Output = stream,
            Write  = bytes => {
                telnet.Send(bytes.Span);
                return Task.CompletedTask;
            },
            Close  = client.Close,
            Filter = telnet.Filter
        };
    }

    //Telnet as RFC 2217 needs it, taken out of what the server sends and answered (RFC 854, without the loops RFC 1143 is about).
    //This end offers to send binary and the COM-PORT-OPTION, and asks the server to send binary and to suppress go-ahead. Once the
    //server agrees to the COM-PORT-OPTION, the port's settings go to it. Every other option is refused. A sequence split between reads
    //waits for the rest.
    internal sealed class Rfc2217(Stream stream, Lock writeLock, LineSettings settings) {
        internal const byte BINARY = 0, COM_PORT_OPTION = 44;

        //The client's COM-PORT-OPTION commands. The server answers each with its own, plus 100.
        internal const byte SET_BAUDRATE = 1, SET_DATASIZE = 2, SET_PARITY = 3, SET_STOPSIZE = 4, SET_CONTROL = 5,
                            SET_LINESTATE_MASK = 10, SET_MODEMSTATE_MASK = 11;

        private const byte IAC = Telnet.IAC, DONT = Telnet.DONT, DO = Telnet.DO, WONT = Telnet.WONT, WILL = Telnet.WILL,
                           SB = Telnet.SB, SE = Telnet.SE, ECHO = Telnet.ECHO, SGA = Telnet.SUPPRESS_GO_AHEAD;
        private const byte NUL = 0, LF = 10, CR = 13;
        private const int MAX_SUBNEGOTIATION = 4096; //a longer one is dropped, as nothing here reads it

        private enum Q : byte { No, Yes, WantYes } //WantYes: asked for, with no answer yet

        private readonly Q[] us = new Q[256];  //the options this end does
        private readonly Q[] him = new Q[256]; //the options the server does
        private readonly List<byte> pending = new List<byte>();
        private bool afterCr;                  //the last byte was a CR, from a server that does not send binary
        private volatile bool sendBinary;

        //Whether the server agreed to the COM-PORT-OPTION, and so has the settings.
        internal bool Agreed => us[COM_PORT_OPTION] == Q.Yes;

        public void Start() {
            us[BINARY] = us[SGA] = us[COM_PORT_OPTION] = Q.WantYes;
            him[BINARY] = him[SGA] = Q.WantYes;

            lock (writeLock) {
                stream.Write([IAC, WILL, BINARY, IAC, DO, BINARY, IAC, WILL, SGA, IAC, DO, SGA, IAC, WILL, COM_PORT_OPTION]);
            }
        }

        //What is typed, with IAC doubled, and a carriage return followed by NUL until the server takes binary.
        public void Send(ReadOnlySpan<byte> bytes) {
            bool binary = sendBinary;
            byte[] output = new byte[bytes.Length * 2];
            int length = 0;

            for (int i = 0; i < bytes.Length; i++) {
                byte b = bytes[i];
                output[length++] = b;
                if (b == IAC) output[length++] = IAC;
                else if (b == CR && !binary && (i + 1 >= bytes.Length || bytes[i + 1] != LF)) output[length++] = NUL;
            }

            lock (writeLock) {
                stream.Write(output, 0, length);
            }
        }

        //Takes the negotiation out of what was read, in place, and returns how many bytes are left.
        public int Filter(byte[] buffer, int count) {
            byte[] input = [..pending, ..buffer.AsSpan(0, count)];
            pending.Clear();

            List<byte> reply = new List<byte>();
            int written = 0;

            for (int i = 0; i < input.Length; i++) {
                byte b = input[i];
                if (b != IAC) {
                    if (b == NUL && afterCr) { //CR NUL is a carriage return alone
                        afterCr = false;
                        continue;
                    }
                    afterCr = b == CR && him[BINARY] != Q.Yes;
                    buffer[written++] = b;
                    continue;
                }

                if (i + 1 >= input.Length) {
                    pending.AddRange(input.AsSpan(i));
                    break;
                }

                byte command = input[i + 1];
                if (command == IAC) { //an escaped data byte
                    buffer[written++] = IAC;
                    afterCr = false;
                    i++;
                }
                else if (command is DO or DONT or WILL or WONT) {
                    if (i + 2 >= input.Length) {
                        pending.AddRange(input.AsSpan(i));
                        break;
                    }
                    Negotiate(command, input[i + 2], reply);
                    i += 2;
                }
                else if (command == SB) { //the server's answers and notifications: nothing here shows them
                    int end = SubnegotiationEnd(input, i + 2);
                    if (end < 0) {
                        if (input.Length - i <= MAX_SUBNEGOTIATION) pending.AddRange(input.AsSpan(i));
                        break;
                    }
                    i = end;
                }
                else {
                    i++; //a command without an option
                }
            }

            if (reply.Count > 0) {
                lock (writeLock) {
                    stream.Write(reply.ToArray());
                }
            }

            return written;
        }

        //Where the IAC SE that ends a subnegotiation is, past any IAC IAC in it, or -1 while it is not all here.
        private static int SubnegotiationEnd(byte[] input, int from) {
            for (int i = from; i + 1 < input.Length; i++) {
                if (input[i] != IAC) continue;
                if (input[i + 1] == SE) return i + 1;
                i++;
            }
            return -1;
        }

        //An answer to a request is not answered, and a request for what is already so is ignored.
        private void Negotiate(byte command, byte option, List<byte> reply) {
            switch (command) {
            case WILL:
                if (him[option] == Q.WantYes) {
                    him[option] = Q.Yes;
                }
                else if (him[option] == Q.No) {
                    bool accept = option is BINARY or SGA or ECHO or COM_PORT_OPTION;
                    if (accept) him[option] = Q.Yes;
                    reply.AddRange([IAC, accept ? DO : DONT, option]);
                }
                break;

            case WONT:
                if (him[option] == Q.Yes) reply.AddRange([IAC, DONT, option]);
                him[option] = Q.No;
                break;

            case DO:
                if (us[option] == Q.WantYes) {
                    Enable(option, reply);
                }
                else if (us[option] == Q.No) {
                    if (option is BINARY or SGA or COM_PORT_OPTION) {
                        reply.AddRange([IAC, WILL, option]);
                        Enable(option, reply);
                    }
                    else {
                        reply.AddRange([IAC, WONT, option]);
                    }
                }
                break;

            case DONT:
                if (us[option] == Q.Yes) reply.AddRange([IAC, WONT, option]);
                us[option] = Q.No;
                if (option == BINARY) sendBinary = false;
                break;
            }
        }

        private void Enable(byte option, List<byte> reply) {
            us[option] = Q.Yes;
            if (option == BINARY) sendBinary = true;
            else if (option == COM_PORT_OPTION) reply.AddRange(SettingsCommands());
        }

        //The port's settings, and no notifications of its line and modem state, which nothing here shows.
        internal byte[] SettingsCommands() {
            List<byte> bytes = new List<byte>();
            uint baud = (uint)settings.BaudRate;

            Subnegotiate(bytes, SET_BAUDRATE, (byte)(baud >> 24), (byte)(baud >> 16), (byte)(baud >> 8), (byte)baud);
            Subnegotiate(bytes, SET_DATASIZE, (byte)settings.DataBits);
            Subnegotiate(bytes, SET_PARITY, (byte)(settings.Parity switch {
                Parity.Odd   => 2,
                Parity.Even  => 3,
                Parity.Mark  => 4,
                Parity.Space => 5,
                _            => 1
            }));
            Subnegotiate(bytes, SET_STOPSIZE, (byte)(settings.StopBits switch {
                StopBits.Two          => 2,
                StopBits.OnePointFive => 3,
                _                     => 1
            }));
            Subnegotiate(bytes, SET_CONTROL, (byte)(settings.FlowControl switch {
                Handshake.XOnXOff       => 2,
                Handshake.RequestToSend => 3,
                _                       => 1
            }));
            Subnegotiate(bytes, SET_LINESTATE_MASK, 0);
            Subnegotiate(bytes, SET_MODEMSTATE_MASK, 0);

            return bytes.ToArray();
        }

        private static void Subnegotiate(List<byte> bytes, byte command, params ReadOnlySpan<byte> value) {
            bytes.AddRange([IAC, SB, COM_PORT_OPTION, command]);
            foreach (byte b in value) {
                bytes.Add(b);
                if (b == IAC) bytes.Add(IAC);
            }
            bytes.AddRange([IAC, SE]);
        }
    }
}
