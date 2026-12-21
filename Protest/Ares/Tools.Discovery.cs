using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Protest.Http;
using Protest.Tools;

namespace Protest.Ares;

//IP discovery: the hosts on the subnet of one of the Pro-test server's network adapters, found as its IP discovery window finds them.
internal static partial class Core {
    private static bool DiscoveryScans(Dictionary<string, string> parameters) => !String.IsNullOrWhiteSpace(parameters.GetValueOrDefault("adapter"));

    //Without an adapter, the adapters, which needs no scan. With one, each host found, by address. With access to the devices database,
    //a host whose IP address a device has, or else whose MAC address, names that device.
    private static byte[] IpDiscoveryHosts(HttpListenerContext ctx, Dictionary<string, string> parameters) {
        IpDiscovery.Adapter[] adapters = IpDiscovery.ListAdapters();
        object[] listed = adapters.Select(adapter => new {
            name      = adapter.Nic.Name,
            address   = $"{adapter.Ip}/{adapter.Cidr}",
            addresses = adapter.Cidr >= 31 ? 0 : (1L << (32 - adapter.Cidr)) - 2 //the scan pings each
        }).ToArray<object>();

        if (!DiscoveryScans(parameters)) {
            return JsonSerializer.SerializeToUtf8Bytes(new { adapters = listed });
        }

        string query = parameters["adapter"].Trim();
        IpDiscovery.Adapter chosen = FindAdapter(adapters, query);
        if (chosen is null) {
            return JsonSerializer.SerializeToUtf8Bytes(new { error = $"No network adapter of the Pro-test server is named {query} or is on its subnet.", adapters = listed });
        }

        IpDiscovery.HostEntry[] hosts = IpDiscovery.DiscoverHosts(chosen.Nic);

        bool devices = Auth.IsAuthorized(ctx, "/db/device/list");
        Dictionary<string, string> macs = devices ? DeviceMacs() : null;

        return JsonSerializer.SerializeToUtf8Bytes(new {
            adapter = $"{chosen.Nic.Name} {chosen.Ip}/{chosen.Cidr}",
            total   = hosts.Length,
            hosts   = hosts.OrderBy(host => AddressOrder(host.ip)).ThenBy(host => host.ip, StringComparer.Ordinal).Select(host => {
                string file = devices ? Protocols.SenderIndex.Resolve(host.ip) : null;
                string match = file is null ? null : "ip";
                if (file is null && devices && MacKey(host.mac) is string mac) {
                    file = macs.GetValueOrDefault(mac);
                    match = file is null ? null : "mac";
                }

                return new {
                    ip           = host.ip,
                    name         = Blank(host.name),
                    mac          = Blank(host.mac),
                    manufacturer = Blank(host.manufacturer),
                    ipv6         = Blank(host.ipv6),
                    services     = String.IsNullOrEmpty(host.services) ? null : host.services.Split(','),
                    device       = file is null ? null : DeviceName(file),
                    match
                };
            }),
            devices = devices ? null : "Hosts were not compared with the devices database: that needs access to it."
        }, monitoringJson);

        static string Blank(string value) => String.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    //An adapter by its name or id, by its own address, or by an IPv4 address on its subnet, with or without a prefix length, such as 192.168.1.0/24.
    //Two adapters can be on one subnet, such as a laptop's wired and wireless: either finds the same hosts, so the first is used.
    private static IpDiscovery.Adapter FindAdapter(IpDiscovery.Adapter[] adapters, string query) {
        IpDiscovery.Adapter named = adapters.FirstOrDefault(adapter => String.Equals(adapter.Nic.Name, query, StringComparison.OrdinalIgnoreCase) || adapter.Nic.Id == query);
        if (named is not null) return named;

        if (!IPAddress.TryParse(query.Split('/')[0].Trim(), out IPAddress address) || address.AddressFamily != AddressFamily.InterNetwork) return null;

        return adapters.FirstOrDefault(adapter => adapter.Ip.Equals(address))
            ?? adapters.FirstOrDefault(adapter => adapter.Mask is not null
                && IpTools.GetNetworkAddress(address, adapter.Mask).Equals(IpTools.GetNetworkAddress(adapter.Ip, adapter.Mask)));
    }

    //IPv4 addresses in numeric order, then the rest
    private static long AddressOrder(string ip) {
        if (!IPAddress.TryParse(ip, out IPAddress address) || address.AddressFamily != AddressFamily.InterNetwork) return long.MaxValue;
        byte[] bytes = address.GetAddressBytes();
        return ((long)bytes[0] << 24) | ((long)bytes[1] << 16) | ((long)bytes[2] << 8) | bytes[3];
    }

    //Each MAC address of the devices, as its 12 hex digits, and the device that has it. One that two devices have is left out, as it names neither.
    private static Dictionary<string, string> DeviceMacs() {
        Dictionary<string, string> macs = new Dictionary<string, string>(StringComparer.Ordinal);
        if (DatabaseInstances.devices is null) return macs;

        HashSet<string> shared = new HashSet<string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, Database.Entry> pair in DatabaseInstances.devices.dictionary) {
            if (!pair.Value.attributes.TryGetValue("mac address", out Database.Attribute attribute) || String.IsNullOrEmpty(attribute?.value)) continue;

            foreach (string value in attribute.value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries)) {
                if (MacKey(value) is not string mac) continue;
                if (macs.TryGetValue(mac, out string existing) && existing != pair.Key) {
                    shared.Add(mac);
                }
                macs[mac] = pair.Key;
            }
        }

        foreach (string mac in shared) {
            macs.Remove(mac);
        }
        return macs;
    }

    private static string MacKey(string mac) {
        if (String.IsNullOrEmpty(mac)) return null;
        string hex = new string(mac.Where(Uri.IsHexDigit).Select(Char.ToUpperInvariant).ToArray());
        return hex.Length == 12 && hex != "000000000000" ? hex : null;
    }
}
