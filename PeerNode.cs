using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Messenger;

internal sealed record Peer(Guid Id, IPAddress Address, int Port)
{
    internal string AddressLabel => $"{Address}:{Port}";
    public override string ToString() => AddressLabel;
}

internal sealed record ChatEntry(DateTimeOffset Time, string Direction, string Body)
{
    public string Heading => $"{Time:dd.MM.yyyy HH:mm:ss}   {Direction}";
}

internal sealed class PeerNode
{
    private const int BeaconSize = 22;
    private const int HeaderSize = 10;
    private const int MessageLimit = 16384;
    private const byte Accepted = 1;
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(6);
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private sealed record SeenPeer(Peer Peer, long LastSeen);

    private readonly CancellationTokenSource stop = new();
    private readonly Guid id = Guid.NewGuid();
    private readonly ConcurrentDictionary<Guid, SeenPeer> peers = new();
    private readonly TcpListener listener;
    private readonly UdpClient udp;
    private readonly IPEndPoint broadcast;
    private Task workers = Task.CompletedTask;

    internal event Action? PeersChanged;
    internal event Action<ChatEntry>? MessageReceived;

    internal IPEndPoint Endpoint { get; }

    internal PeerNode(NetworkSettings settings)
    {
        var endpoints = settings.Endpoints();
        broadcast = new IPEndPoint(endpoints.Broadcast, settings.DiscoveryPort);
        listener = new TcpListener(endpoints.Address, settings.Port);
        udp = new UdpClient(AddressFamily.InterNetwork);
        try
        {
            listener.Start(16);
            Endpoint = (IPEndPoint)listener.LocalEndpoint;
            udp.ExclusiveAddressUse = false;
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.EnableBroadcast = true;
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, settings.DiscoveryPort));
        }
        catch
        {
            udp.Dispose();
            listener.Stop();
            stop.Dispose();
            throw;
        }
    }

    internal void Start() => workers = Task.WhenAll(
        Task.Run(AdvertiseAsync), Task.Run(DiscoverAsync), Task.Run(AcceptAsync));

    internal Peer[] Snapshot() => peers.Values.Select(x => x.Peer)
        .OrderBy(x => x.AddressLabel, StringComparer.Ordinal).ToArray();

    internal async Task SendAsync(Peer peer, string text)
    {
        byte[] body = Utf8.GetBytes(text);
        if (body.Length is 0 or > MessageLimit)
            throw new InvalidDataException("Недопустимый размер сообщения.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        timeout.CancelAfter(ConnectionTimeout);
        CancellationToken token = timeout.Token;

        using var client = new TcpClient(AddressFamily.InterNetwork);
        client.Client.Bind(new IPEndPoint(Endpoint.Address, 0));
        await client.ConnectAsync(peer.Address, peer.Port, token);
        using var stream = client.GetStream();

        var header = new byte[HeaderSize];
        "MSG1"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(4, 2), (ushort)Endpoint.Port);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(6, 4), body.Length);
        await stream.WriteAsync(header, token);
        await stream.WriteAsync(body, token);

        byte[] reply = new byte[1];
        await stream.ReadExactlyAsync(reply, token);
        if (reply[0] != Accepted)
            throw new InvalidDataException("Получено неверное подтверждение.");
    }

    internal async Task StopAsync()
    {
        stop.Cancel();
        try
        {
            await workers;
        }
        finally
        {
            listener.Stop();
            udp.Dispose();
            stop.Dispose();
        }
    }

    private async Task AdvertiseAsync()
    {
        var packet = new byte[BeaconSize];
        "LAN1"u8.CopyTo(packet);
        id.TryWriteBytes(packet.AsSpan(4, 16));
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(20, 2), (ushort)Endpoint.Port);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            do
            {
                try
                {
                    await udp.SendAsync(packet.AsMemory(), broadcast, stop.Token);
                }
                catch (SocketException error)
                {
                    ErrorLog.Record("Отправка объявления UDP", error);
                }

                bool removed = false;
                foreach (var item in peers)
                {
                    if (Environment.TickCount64 - item.Value.LastSeen >= 7000)
                        removed |= peers.TryRemove(item);
                }
                if (removed)
                    PeersChanged?.Invoke();
            }
            while (await timer.WaitForNextTickAsync(stop.Token));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    private async Task DiscoverAsync()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var packet = await udp.ReceiveAsync(stop.Token);
                    if (packet.Buffer.Length != BeaconSize || !packet.Buffer.AsSpan(0, 4).SequenceEqual("LAN1"u8))
                        continue;

                    var sender = new Guid(packet.Buffer.AsSpan(4, 16));
                    int port = BinaryPrimitives.ReadUInt16BigEndian(packet.Buffer.AsSpan(20, 2));
                    if (sender == id || port == 0)
                        continue;

                    var peer = new Peer(sender, packet.RemoteEndPoint.Address, port);
                    bool changed = !peers.TryGetValue(sender, out var old) || old.Peer != peer;
                    peers[sender] = new SeenPeer(peer, Environment.TickCount64);
                    if (changed)
                        PeersChanged?.Invoke();
                }
                catch (SocketException error)
                {
                    ErrorLog.Record("Приём объявления UDP", error);
                    await Task.Delay(350, stop.Token);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    private async Task AcceptAsync()
    {
        var active = new List<Task>();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                active.RemoveAll(task => task.IsCompletedSuccessfully);
                if (active.Count >= 16)
                {
                    var finished = await Task.WhenAny(active);
                    active.Remove(finished);
                    await finished;
                }

                try
                {
                    var client = await listener.AcceptTcpClientAsync(stop.Token);
                    active.Add(ReceiveMessageAsync(client));
                }
                catch (SocketException error)
                {
                    ErrorLog.Record("Приём соединения TCP", error);
                    await Task.Delay(350, stop.Token);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        finally
        {
            await Task.WhenAll(active);
        }
    }

    private async Task ReceiveMessageAsync(TcpClient client)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
        {
            timeout.CancelAfter(ConnectionTimeout);
            CancellationToken token = timeout.Token;
            try
            {
                var remote = (IPEndPoint)client.Client.RemoteEndPoint!;
                using var stream = client.GetStream();
                byte[] header = new byte[HeaderSize];
                await stream.ReadExactlyAsync(header, token);
                int port = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4, 2));
                int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(6, 4));
                if (!header.AsSpan(0, 4).SequenceEqual("MSG1"u8) || port == 0 || length is <= 0 or > MessageLimit)
                    throw new InvalidDataException("Получен неверный заголовок сообщения.");

                byte[] body = new byte[length];
                await stream.ReadExactlyAsync(body, token);
                string text = Utf8.GetString(body);
                MessageReceived?.Invoke(new ChatEntry(DateTimeOffset.Now, $"{remote.Address}:{port} → Вы", text));
                await stream.WriteAsync(new byte[] { Accepted }, token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
            catch (Exception error) when (error is IOException or SocketException or InvalidDataException
                                          or DecoderFallbackException or OperationCanceledException)
            {
                ErrorLog.Record("Приём сообщения TCP", error);
            }
        }
    }
}
