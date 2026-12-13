using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace Messenger;

internal sealed record NetworkSettings(string? Address = null, int Port = 0, int DiscoveryPort = 39841)
{
    internal static NetworkSettings Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "config.json");
        var settings = File.Exists(path)
            ? JsonSerializer.Deserialize<NetworkSettings>(File.ReadAllText(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            : new NetworkSettings();

        if (settings is null || settings.Port is < 0 or > 65535 ||
            settings.DiscoveryPort is < 1 or > 65535)
            throw new InvalidDataException("Проверьте номера портов в config.json.");

        return settings;
    }

    internal (IPAddress Address, IPAddress Broadcast) Endpoints()
    {
        var candidates = NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.OperationalStatus == OperationalStatus.Up)
            .Select(nic => (Properties: nic.GetIPProperties(), nic.NetworkInterfaceType))
            .SelectMany(adapter => adapter.Properties.UnicastAddresses
                .Where(info => IsV4(info.Address))
                .Select(info => (Info: info,
                    HasGateway: adapter.Properties.GatewayAddresses.Any(g => IsV4(g.Address)),
                    WiFi: adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)))
            .OrderBy(adapter => IPAddress.IsLoopback(adapter.Info.Address))
            .ThenByDescending(adapter => adapter.HasGateway && IsPrivate(adapter.Info.Address))
            .ThenByDescending(adapter => adapter.HasGateway)
            .ThenByDescending(adapter => adapter.WiFi)
            .Select(adapter => adapter.Info)
            .ToArray();

        if (Address is null)
        {
            var preferred = candidates.FirstOrDefault(info => !IPAddress.IsLoopback(info.Address))
                ?? candidates.FirstOrDefault();
            return preferred is null
                ? (IPAddress.Loopback, IPAddress.Broadcast)
                : (preferred.Address, BroadcastFor(preferred));
        }

        if (!IPAddress.TryParse(Address, out var address) || !IsV4(address))
            throw new InvalidDataException("Укажите IPv4-адрес сетевого интерфейса в config.json.");

        var chosen = candidates.FirstOrDefault(info => info.Address.Equals(address));
        if (chosen is null)
            throw new InvalidDataException("Указанный в config.json адрес не назначен сетевому интерфейсу.");

        return (chosen.Address, BroadcastFor(chosen));
    }

    private static bool IsV4(IPAddress address) => address.AddressFamily == AddressFamily.InterNetwork;

    private static bool IsPrivate(IPAddress address)
    {
        byte[] bytes = address.GetAddressBytes();
        return bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            || (bytes[0] == 192 && bytes[1] == 168);
    }

    private static IPAddress BroadcastFor(UnicastIPAddressInformation info)
    {
        byte[] address = info.Address.GetAddressBytes();
        byte[] mask = info.IPv4Mask.GetAddressBytes();
        for (int i = 0; i < address.Length; i++)
            address[i] |= (byte)~mask[i];

        return new IPAddress(address);
    }
}
