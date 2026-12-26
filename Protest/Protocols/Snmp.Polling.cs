using Protest.Tools;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;
using System.Threading;
using Protest.Http;

namespace Protest.Protocols.Snmp;

internal static partial class Polling {

    internal enum SnmpOperation : byte {
        Get, Set, Walk
    }

    internal static byte[] GetHandler(HttpListenerContext ctx)
        => SnmpHandler(ctx, SnmpOperation.Get);

    internal static byte[] SetHandler(HttpListenerContext ctx)
        => SnmpHandler(ctx, SnmpOperation.Set);

    internal static byte[] WalkHandler(HttpListenerContext ctx)
        => SnmpHandler(ctx, SnmpOperation.Walk);

    private static byte[] SnmpHandler(HttpListenerContext ctx, SnmpOperation operation) {
        Dictionary<string, string> parameters = Listener.ParseQuery(ctx);

        if (parameters is null) { return Data.CODE_INVALID_ARGUMENT.Array; }

        //The community and the OIDs come in the body, the rest in the query.
        try {
            using JsonDocument body = JsonDocument.Parse(ctx.Request.InputStream);
            parameters["community"] = body.RootElement.TryGetProperty("community", out JsonElement communityElement) ? communityElement.GetString() : null;
            parameters["oid"]       = body.RootElement.TryGetProperty("oid", out JsonElement oidElement) ? oidElement.GetString() : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) {
            return Data.CODE_INVALID_ARGUMENT.Array;
        }

        return Poll(parameters, operation);
    }

    //Shared by the SNMP polling window and Ares. Parameters: target, ver, timeout, community, oid,
    //cred (the SNMPv3 profile) and value (for set). Returns [oid, type, value] arrays.
    internal static byte[] Poll(Dictionary<string, string> parameters, SnmpOperation operation) {
        parameters.TryGetValue("target",    out string target);
        parameters.TryGetValue("ver",       out string versionString);
        parameters.TryGetValue("timeout",   out string timeoutString);
        parameters.TryGetValue("community", out string communityString);
        parameters.TryGetValue("oid",       out string oidString);

        if (String.IsNullOrWhiteSpace(target)) { return Data.CODE_INVALID_ARGUMENT.Array; }
        target = target.Trim();

        if (!IPAddress.TryParse(target, out IPAddress targetIp)) {
            try {
                targetIp = System.Net.Dns.GetHostEntry(target).AddressList[0];
            }
            catch {
                return "{\"error\":\"No such host is known\"}"u8.ToArray();
            }
        }

        VersionCode version = versionString switch {
            "1" => VersionCode.V1,
            "3" => VersionCode.V3,
            _   => VersionCode.V2
        };

        if (String.IsNullOrEmpty(communityString)) { communityString = "public"; }
        OctetString community = new OctetString(communityString);

        if (!Int32.TryParse(timeoutString, out int timeout) || timeout < 1) {
            timeout = 5_000;
        }

        string[] oidArray = (oidString ?? String.Empty).Split(new char[] { ' ', ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
        if (oidArray.Length == 0) return Data.CODE_INVALID_ARGUMENT.Array;

        try {
            OctetString? data = null;
            if (operation == SnmpOperation.Set) {
                parameters.TryGetValue("value", out string valueString);
                if (valueString is null) { return Data.CODE_INVALID_ARGUMENT.Array; }
                data = new OctetString(valueString);
            }

            if (version == VersionCode.V3) {
                parameters.TryGetValue("cred", out string credentialsString);
                if (String.IsNullOrEmpty(credentialsString)) {
                    return Data.CODE_INVALID_ARGUMENT.Array;
                }

                Tools.SnmpProfiles.Profile[] profiles = Tools.SnmpProfiles.Load();
                Tools.SnmpProfiles.Profile profile = profiles.First(o=> o.guid.ToString() == credentialsString);

                return ParseResponseToBytes(SnmpRequestV3(targetIp, timeout, profile, oidArray, operation, data));
            }

            return ParseResponseToBytes(SnmpRequestV1V2(targetIp, version, timeout, community, oidArray, operation, data));
        }
        catch (Exception ex) {
            return Encoding.UTF8.GetBytes($"{{\"error\":\"{Data.EscapeJsonText(ex.Message)}\"}}");
        }
    }

    internal static IList<Variable> SnmpRequestV1V2(IPAddress ipAddress, VersionCode version, int timeout, string communityString, string[] oidArray, SnmpOperation operation, string dataString = null) {
        IPEndPoint endpoint = new IPEndPoint(ipAddress, 161);
        OctetString community = new OctetString(communityString);
        OctetString? data = dataString is null ? null : new OctetString(dataString);
        return SnmpRequestV1V2(endpoint, version, timeout, community, oidArray, operation, data);
    }

    internal static IList<Variable> SnmpRequestV1V2(IPAddress ipAddress, VersionCode version, int timeout, OctetString community, string[] oidArray, SnmpOperation operation, OctetString? data = null) {
        IPEndPoint endpoint = new IPEndPoint(ipAddress, 161);
        return SnmpRequestV1V2(endpoint, version, timeout, community, oidArray, operation, data);
    }

    internal static IList<Variable> SnmpRequestV1V2(IPEndPoint endpoint, VersionCode version, int timeout, OctetString community, string[] oidArray, SnmpOperation operation, OctetString? data = null) {
        if (operation == SnmpOperation.Get) {
            IList<Variable> oidList = oidArray
                .Select(o=> new Variable(new ObjectIdentifier(o.Trim())))
                .ToList();

            IList<Variable> result = Messenger.Get(version, endpoint, community, oidList, timeout);
            return result;
        }
        else if (operation == SnmpOperation.Set) {
            IList<Variable> oidList = oidArray
                .Select(o=> new Variable(new ObjectIdentifier(o.Trim()), data))
                .ToList();

            IList<Variable> result = Messenger.Set(version, endpoint, community, oidList, timeout);
            return result;
        }
        else if (operation == SnmpOperation.Walk) {
            ObjectIdentifier oid = new ObjectIdentifier(oidArray[0]);

            List<Variable> result = new List<Variable>();
            _ = Messenger.Walk(version, endpoint, community, oid, result, timeout, WalkMode.WithinSubtree);
            return result;
        }
        else {
            throw new Exception("Invalid operation");
        }
    }

    internal static IList<Variable> SnmpRequestV3(IPAddress ipAddress, int timeout, Tools.SnmpProfiles.Profile profile, string[] oidArray, SnmpOperation operation, OctetString? data = null) {
        IPEndPoint endpoint = new IPEndPoint(ipAddress, 161);
        return SnmpRequestV3(endpoint, timeout, profile, oidArray, operation, data);
    }

    internal static IList<Variable> SnmpRequestV3(IPEndPoint endpoint, int timeout, Tools.SnmpProfiles.Profile profile, string[] oidArray, SnmpOperation operation, OctetString? data = null) {
        OctetString username            = new OctetString(profile.username);
        OctetString context             = new OctetString(profile.context);
        string authenticationPassphrase = profile.authPassword;
        string privacyPassphrase        = profile.privacyPassword;

#pragma warning disable CS0618 //warn end user

        IAuthenticationProvider authenticationProvider = profile.authAlgorithm switch {
            Tools.SnmpProfiles.AuthenticationAlgorithm.MD5    => new MD5AuthenticationProvider(new OctetString(authenticationPassphrase)),
            Tools.SnmpProfiles.AuthenticationAlgorithm.SHA1   => new SHA1AuthenticationProvider(new OctetString(authenticationPassphrase)),
            Tools.SnmpProfiles.AuthenticationAlgorithm.SHA256 => new SHA256AuthenticationProvider(new OctetString(authenticationPassphrase)),
            Tools.SnmpProfiles.AuthenticationAlgorithm.SHA384 => new SHA384AuthenticationProvider(new OctetString(authenticationPassphrase)),
            Tools.SnmpProfiles.AuthenticationAlgorithm.SHA512 => new SHA512AuthenticationProvider(new OctetString(authenticationPassphrase)),
            _ => new SHA256AuthenticationProvider(new OctetString(authenticationPassphrase)),
        };

        IPrivacyProvider privacyProvider = profile.privacyAlgorithm switch {
            Tools.SnmpProfiles.PrivacyAlgorithm.DES    => new DESPrivacyProvider(new OctetString(privacyPassphrase), authenticationProvider),
            Tools.SnmpProfiles.PrivacyAlgorithm.AES128 => new AESPrivacyProvider(new OctetString(privacyPassphrase), authenticationProvider),
            Tools.SnmpProfiles.PrivacyAlgorithm.AES192 => new AES192PrivacyProvider(new OctetString(privacyPassphrase), authenticationProvider),
            Tools.SnmpProfiles.PrivacyAlgorithm.AES256 => new AES256PrivacyProvider(new OctetString(privacyPassphrase), authenticationProvider),
            _ => new AESPrivacyProvider(new OctetString(privacyPassphrase), authenticationProvider),
        };

#pragma warning restore CS0618

        Discovery discovery = Messenger.GetNextDiscovery(SnmpType.GetRequestPdu);
        ISnmpMessage report = discovery.GetResponse(timeout, endpoint);

        if (operation == SnmpOperation.Get) {
            GetRequestMessage request = new GetRequestMessage(
                VersionCode.V3,
                Messenger.NextMessageId,
                Messenger.NextRequestId,
                username,
                context,
                oidArray.Select(o=> new Variable(new ObjectIdentifier(o.Trim()))).ToList(),
                privacyProvider,
                Messenger.MaxMessageSize,
                report);

            return VariablesV3(request.GetResponse(timeout, endpoint));
        }
        else if (operation == SnmpOperation.Set) {
            SetRequestMessage request = new SetRequestMessage(
                VersionCode.V3,
                Messenger.NextMessageId,
                Messenger.NextRequestId,
                username,
                context,
                oidArray.Select(o=> new Variable(new ObjectIdentifier(o.Trim()), data)).ToList(),
                privacyProvider,
                Messenger.MaxMessageSize,
                report);

            ISnmpMessage response = request.GetResponse(timeout, endpoint);
            IList<Variable> variables = VariablesV3(response);

            //a refused set carries the requested values back, only the status tells
            ErrorCode error = response.Pdu().ErrorStatus.ToErrorCode();
            if (error != ErrorCode.NoError) throw new SnmpException($"SNMPv3 set refused: {error}");

            return variables;
        }
        else if (operation == SnmpOperation.Walk) {
            List<Variable> result = new List<Variable>();
            bool resent = false;

            foreach (string baseOid in oidArray) {
                ObjectIdentifier currentOid = new ObjectIdentifier(baseOid);
                string prefix = $"{currentOid}.";

                while (true) {
                    try {
                        GetNextRequestMessage request = new GetNextRequestMessage(
                            VersionCode.V3,
                            Messenger.NextMessageId,
                            Messenger.NextRequestId,
                            username,
                            context,
                            new List<Variable> { new Variable(currentOid) },
                            privacyProvider,
                            Messenger.MaxMessageSize,
                            report);

                        ISnmpMessage response = request.GetResponse(timeout, endpoint);

                        //the walk takes over 150 seconds, or the agent restarted: its report has the current time
                        if (!resent && IsOutsideTimeWindow(response)) {
                            report = response;
                            resent = true;
                            continue;
                        }
                        resent = false;

                        IList<Variable> variables = VariablesV3(response);
                        if (variables.Count == 0) break;

                        Variable nextVar = variables[0];
                        if (nextVar.Id == currentOid) break; //the end of the MIB, or an error: the requested oid comes back
                        if (!nextVar.Id.ToString().StartsWith(prefix, StringComparison.Ordinal)) break;

                        result.Add(nextVar);
                        currentOid = nextVar.Id;
                    }
                    catch (Exception ex) when (result.Count > 0 && (ex is SnmpException || IsTimeout(ex))) {
                        return result;
                    }
                }
            }

            return result;
        }
        else {
            throw new Exception("Invalid operation");
        }
    }

    //An agent refuses a request, for a wrong password for example, with a report that carries one of its error counters.
    private static IList<Variable> VariablesV3(ISnmpMessage response) {
        IList<Variable> variables = response.Variables();
        if (response.TypeCode() != SnmpType.ReportPdu) return variables;

        string oid = variables.Count > 0 ? variables[0].Id.ToString() : null;
        throw new SnmpException(oid switch {
            "1.3.6.1.6.3.12.1.5.0"   => "Unknown SNMPv3 context",
            "1.3.6.1.6.3.15.1.1.1.0" => "Unsupported SNMPv3 security level",
            "1.3.6.1.6.3.15.1.1.2.0" => "SNMPv3 request outside the time window",
            "1.3.6.1.6.3.15.1.1.3.0" => "Unknown SNMPv3 username",
            "1.3.6.1.6.3.15.1.1.5.0" => "Wrong SNMPv3 authentication password or algorithm",
            "1.3.6.1.6.3.15.1.1.6.0" => "Wrong SNMPv3 privacy password or algorithm",
            _                        => $"SNMPv3 request refused: {oid ?? "no reason given"}"
        });
    }

    private static bool IsOutsideTimeWindow(ISnmpMessage response)
        => response.TypeCode() == SnmpType.ReportPdu && response.Variables().Any(o=> o.Id == Messenger.NotInTimeWindow);

    internal static Dictionary<string, string>ParseResponse(IList<Variable> result, bool preserveOctet = false) {
        if (result is null || result.Count == 0) return null;

        Dictionary<string, string> data = new Dictionary<string, string>();

        for (int i = 0; i < result.Count; i++) {
            string value = ParseVariable(result[i], preserveOctet);
            if (value is null) continue;
            data.Add(result[i].Id.ToString(), value);
        }

        return data;
    }

    internal static Dictionary<string, byte[]> ParseResponseBytes(IList<Variable> result, bool preserveOctet = false) {
        if (result is null || result.Count == 0) return null;

        Dictionary<string, byte[]> data = new Dictionary<string, byte[]>();

        for (int i = 0; i < result.Count; i++) {
            data.Add(result[i].Id.ToString(), result[i].Data.ToBytes());
        }

        return data;
    }

    internal static string ParseVariable(Variable variable, bool preserveOctet = false) {
        switch (variable.Data.TypeCode) {
        case SnmpType.Null:
        case SnmpType.NoSuchObject:
        case SnmpType.NoSuchInstance:
            return null;

        case SnmpType.OctetString:
            OctetString octet = (OctetString)variable.Data;
            return preserveOctet
                ? octet.ToString()
                : Encoding.UTF8.GetString(octet.GetRaw()).Trim();

        default:
            return variable.Data.ToString().Trim();
        }
    }

    private static byte[] ParseResponseToBytes(IList<Variable> result) {
        if (result is null || result.Count == 0) {
            return "[]"u8.ToArray();
        }

        StringBuilder builder = new StringBuilder();
        builder.Append('[');

        for (int i = 0; i < result.Count; i++) {
            if (i > 0) { builder.Append(','); }

            string type = result[i].Data.TypeCode switch {
                SnmpType.EndMarker         => "end marker",
                SnmpType.Integer32         => "integer",
                SnmpType.OctetString       => "octet-string",
                SnmpType.Null              => "null",
                SnmpType.ObjectIdentifier  => "object id",
                SnmpType.Sequence          => "sequence",
                SnmpType.IPAddress         => "ip address",
                SnmpType.Counter32         => "counter 32",
                SnmpType.Gauge32           => "gauge 32",
                SnmpType.TimeTicks         => "time ticks",
                SnmpType.Opaque            => "opaque",
                SnmpType.NetAddress        => "net address",
                SnmpType.Counter64         => "counter 64",
                SnmpType.Unsigned32        => "unsigned 32",
                SnmpType.NoSuchObject      => "no such object",
                SnmpType.NoSuchInstance    => "no such instance",
                SnmpType.EndOfMibView      => "end of MIB view",
                SnmpType.GetRequestPdu     => "get request PDU",
                SnmpType.GetNextRequestPdu => "get next request PDU",
                SnmpType.ResponsePdu       => "response PDU",
                SnmpType.SetRequestPdu     => "set request PDU",
                SnmpType.TrapV1Pdu         => "trap v1 PDU",
                SnmpType.GetBulkRequestPdu => "get bulk request PDU",
                SnmpType.InformRequestPdu  => "inform request PDU",
                SnmpType.TrapV2Pdu         => "trap v2 PDU",
                SnmpType.ReportPdu         => "report PDU",
                _=> "unknown"
            };

            builder.Append('[');

            //oid
            builder.Append($"\"{Data.EscapeJsonText(result[i].Id.ToString())}\",");

            //type
            builder.Append($"\"{type}\",");

            //value
            if (result[i].Data.TypeCode == SnmpType.Null ||
                result[i].Data.TypeCode == SnmpType.NoSuchObject ||
                result[i].Data.TypeCode == SnmpType.NoSuchInstance) {
                builder.Append("\"--\"");
            }
            else if (result[i].Data.TypeCode == SnmpType.OctetString) {
                byte[] bytes = result[i].Data.ToBytes();

                if (bytes.Length == 0) {
                    builder.Append("\"\"");
                }
                else if (bytes.Length < 2) {
                    builder.Append('\"');
                    for (int j = 0; j < bytes.Length; j++) {
                        builder.Append($"{bytes[j]:X2}");
                    }
                    builder.Append('\"');
                }
                else {
                    builder.Append('\"');
                    builder.Append(ParseOctetStringAsHex(bytes));
                    builder.Append('\"');
                }
            }
            else {
                builder.Append($"\"{Data.EscapeJsonText(result[i].Data.ToString())}\"");
            }
            builder.Append(']');
        }

        builder.Append(']');

        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    internal static Dictionary<string, long> ParseLongResponse(IList<Variable> result) {
        if (result is null || result.Count == 0) return null;

        Dictionary<string, long> data = new Dictionary<string, long>(result.Count);

        foreach (Variable variable in result) {
            if (variable.Data is null) continue;

            switch (variable.Data) {
            case Integer32 i32:
                data[variable.Id.ToString()] = i32.ToInt32();
                break;

            case Counter32 c32:
                data[variable.Id.ToString()] = c32.ToUInt32();
                break;

            case Gauge32 g32:
                data[variable.Id.ToString()] = g32.ToUInt32();
                break;

            case TimeTicks ticks:
                data[variable.Id.ToString()] = ticks.ToUInt32();
                break;

            case Counter64 c64:
                data[variable.Id.ToString()] = (long)c64.ToUInt64();
                break;

            default:
                if (long.TryParse(variable.Data.ToString(), out long parsed)) {
                    data[variable.Id.ToString()] = parsed;
                }
                break;
            }
        }

        return data;
    }

    internal static string ParseOctetStringAsHex(byte[] bytes) {
        if (bytes.Length < 2) return String.Empty;

        byte lenByte = bytes[1];
        int size, startIndex;
        if (lenByte < 128) {
            size = lenByte;
            startIndex = 2;
        }
        else {
            int lenBytesCount = lenByte & 0x7F;
            size = 0;
            for (int j = 0; j < Math.Min(lenBytesCount, bytes.Length - 2); j++) {
                size = (size << 8) + bytes[2 + j];
            }
            startIndex = 2 + lenBytesCount;
        }

        int count = Math.Min(size, bytes.Length - startIndex);
        if (count <= 0) return String.Empty;

        Span<char> hex = stackalloc char[count * 2];
        for (int i = 0; i < count; i++) {
            byte b = bytes[startIndex + i];
            hex[i * 2] = GetHexChar(b >> 4);
            hex[i * 2 + 1] = GetHexChar(b & 0x0F);
        }

        return hex.ToString();

        static char GetHexChar(int value) => (char)(value < 10 ? '0' + value : 'A' + (value - 10));
    }

    private static bool IsTimeout(Exception ex)
        => ex is System.TimeoutException or Lextm.SharpSnmpLib.Messaging.TimeoutException or SnmpTimeoutException;

    internal static (IList<Variable>, SnmpProfiles.Profile) SnmpQueryTrialAndError(IPAddress target, SnmpProfiles.Profile[] snmpProfiles, string[] oids, CancellationToken token) {
        for (int i = 0; i < snmpProfiles.Length; i++) {
            if (token.IsCancellationRequested) return (null, null);
            IList<Variable> result = SnmpQuery(target, snmpProfiles[i], oids, Polling.SnmpOperation.Get);

            if (result is not null) {
                return (result, snmpProfiles[i]);
            }
        }

        return (null, null);
    }

    internal static IList<Variable> SnmpQuery(IPAddress target, SnmpProfiles.Profile profile, string[] oids, SnmpOperation operation) {
        if (profile is null) return null;

        if (profile.version == 3) {
            try {
                return Protocols.Snmp.Polling.SnmpRequestV3(
                    target,
                    3000,
                    profile,
                    oids,
                    operation
                );
            }
            catch {
                return null;
            }
        }
        else {
            VersionCode version = profile.version switch {
                1 => VersionCode.V1,
                _ => VersionCode.V2
            };

            List<Variable> result = new List<Variable>();

            for (int i = 0; i < oids.Length; i++) {
                try {
                    IList<Variable> single = Protocols.Snmp.Polling.SnmpRequestV1V2(
                        target,
                        version,
                        3000,
                        profile.community,
                        new string[] { oids[i] },
                        operation
                    );

                    for (int j = 0; j < single.Count; j++) {
                        result.Add(single[j]);
                    }
                }
                catch (Exception ex) when (IsTimeout(ex)) {
                    //do nothing
                }
                catch (Exception ex) {
                    Logger.Debug(ex);
                }
            }

            return result.Count > 0 ? result : null;
        }
    }

}