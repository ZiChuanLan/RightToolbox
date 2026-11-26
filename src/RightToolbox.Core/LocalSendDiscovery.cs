using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace RightToolbox.Core;

public sealed record LocalSendDevice(string Alias, string Ip, int Port, string DeviceModel, string Fingerprint)
{
    public string DisplayLabel => $"{Alias} ({Ip}:{Port})" + (string.IsNullOrWhiteSpace(DeviceModel) ? "" : $" · {DeviceModel}");
}

public static class LocalSendDiscovery
{
    private const string MulticastIp = "224.0.0.167";
    private const int DefaultPort = 53317;

    public static async Task<LocalSendDevice[]> DiscoverAsync(TimeSpan timeout, CancellationToken cancellation = default)
    {
        var found = new Dictionary<string, LocalSendDevice>(StringComparer.OrdinalIgnoreCase);
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.EnableBroadcast = true;
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

        try { udp.JoinMulticastGroup(IPAddress.Parse(MulticastIp)); } catch (SocketException) { }

        var localAlias = Environment.MachineName;
        var announce = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            alias = localAlias,
            version = "2.1",
            deviceModel = "Windows",
            deviceType = "desktop",
            fingerprint = "rt-" + Guid.NewGuid().ToString("N")[..16],
            port = DefaultPort,
            protocol = "https",
            download = false,
            announce = true
        }));

        try { await udp.SendAsync(announce, new IPEndPoint(IPAddress.Parse(MulticastIp), DefaultPort), cancellation); }
        catch (SocketException) { }

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var addr in nic.GetIPProperties().UnicastAddresses)
            {
                if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                try
                {
                    var ipBytes = addr.Address.GetAddressBytes();
                    var maskBytes = addr.IPv4Mask.GetAddressBytes();
                    var bcastBytes = new byte[4];
                    for (var i = 0; i < 4; i++) bcastBytes[i] = (byte)(ipBytes[i] | ~maskBytes[i]);
                    await udp.SendAsync(announce, new IPEndPoint(new IPAddress(bcastBytes), DefaultPort), cancellation);
                }
                catch (Exception ex) when (ex is SocketException or NotSupportedException) { }
            }
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        cts.CancelAfter(timeout);

        while (!cts.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(cts.Token);
                using var doc = JsonDocument.Parse(result.Buffer);
                var root = doc.RootElement;
                var alias = root.TryGetProperty("alias", out var a) ? a.GetString() ?? "LocalSend" : "LocalSend";
                if (string.Equals(alias, localAlias, StringComparison.Ordinal) && result.RemoteEndPoint.Address.Equals(IPAddress.Loopback))
                    continue;
                var port = root.TryGetProperty("port", out var p) && p.TryGetInt32(out var pv) ? pv : DefaultPort;
                var model = root.TryGetProperty("deviceModel", out var m) ? m.GetString() ?? "" : "";
                var fp = root.TryGetProperty("fingerprint", out var f) ? f.GetString() ?? "" : "";
                var ip = result.RemoteEndPoint.Address.ToString();
                found[$"{ip}:{port}"] = new LocalSendDevice(alias, ip, port, model, fp);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) when (ex is SocketException or JsonException) { }
        }

        return found.Values.OrderBy(d => d.Alias, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
