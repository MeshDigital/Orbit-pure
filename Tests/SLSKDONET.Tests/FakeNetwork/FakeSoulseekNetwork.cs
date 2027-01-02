using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SLSKDONET.Tests.FakeNetwork;

/// <summary>What a pretend peer shares and how it treats a download request.</summary>
public sealed record FakePeer(string Name)
{
    public string[] Files { get; init; } = [];
    public string[] LockedFiles { get; init; } = [];
    public int QueueLength { get; init; }
    public bool FreeSlot { get; init; } = true;
    public TimeSpan ReplyAfter { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Replies only once this is done. For an order of replies: a delay alone swaps them on a busy machine.</summary>
    public Task ReplyOnce { get; init; } = Task.CompletedTask;

    /// <summary>How long a request waits in the queue before the file is sent. Null: never sent.</summary>
    public TimeSpan? SendAfter { get; init; }

    /// <summary>The answer to a download request, e.g. "Queued" or "Banned".</summary>
    public string RequestAnswer { get; init; } = "Queued";

    /// <summary>Places to report, one per question; the last one repeats. Empty: never answers.</summary>
    public int[] Places { get; init; } = [];

    /// <summary>Goes offline once the client has asked for its place this many times.</summary>
    public int? OfflineAfterQuestions { get; init; }
}

/// <summary>
/// A Soulseek server and its peers on this machine, speaking the real protocol to the real
/// Soulseek.NET library. ORBIT's worst search and queue faults sat between the two, where mocks of
/// <c>ISoulseekAdapter</c> can't see them. Holds only made-up names; nothing leaves the computer.
/// </summary>
public sealed class FakeSoulseekNetwork : IAsyncDisposable
{
    public const int FileSize = 40_000;

    private readonly TcpListener _server = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _serverWrite = new(1);
    private readonly ConcurrentDictionary<string, (FakePeer Peer, TcpListener Listener)> _peers = new();
    private readonly ConcurrentDictionary<string, int> _questions = new();
    private readonly int _clientPort;
    private int _token = 1000;

    /// <summary>Searches the server takes but passes to nobody, without saying so: a shadow ban, or a blocked name.</summary>
    public Func<string, bool> IgnoresSearch { get; set; } = _ => false;

    private readonly ConcurrentDictionary<string, NetworkStream> _openToClient = new();

    public FakeSoulseekNetwork(int clientPort, params FakePeer[] peers)
    {
        _clientPort = clientPort;
        foreach (var peer in peers)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            _peers[peer.Name] = (peer, listener);
            _ = AcceptDirectAsync(peer, listener);
        }

        _server.Start();
        _ = ServeAsync();
    }

    public int Port => ((IPEndPoint)_server.LocalEndpoint).Port;

    /// <summary>The search texts exactly as they were sent.</summary>
    public ConcurrentQueue<string> SearchesSent { get; } = new();

    public int PlaceQuestions(string peer) => _questions.GetValueOrDefault(peer);

    /// <summary>A port nothing listens on, for the client's own listener.</summary>
    public static int FreePort()
    {
        // Below the range the system hands out by itself (from 32768 on Linux, 49152 elsewhere). A port from that
        // range was sometimes given to another connection before the client got to listen on it.
        while (true)
        {
            var port = FirstPort + (int)((uint)Interlocked.Increment(ref _nextPort) % PortCount);
            try
            {
                using var listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                return port;
            }
            catch (SocketException)
            {
                // intentional: in use or reserved, so the next one is tried.
            }
        }
    }

    private const int FirstPort = 20000, PortCount = 12000;
    private static int _nextPort = Random.Shared.Next(PortCount); // test runs beside each other start apart

    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                using var client = await _server.AcceptTcpClientAsync(_stop.Token);
                var stream = client.GetStream();
                while (true)
                {
                    var message = await ReadAsync(stream);
                    switch (BitConverter.ToInt32(message))
                    {
                        case 1: // login
                            await WriteToServerClientAsync(stream, new Message(1).Byte(1).Text("hi").Bytes(1, 0, 0, 127).Text("hash").Byte(0));
                            break;
                        case 3: // where is this peer?
                            await AnswerAddressAsync(stream, ReadText(message, 4));
                            break;
                        case 26: // search
                            var token = BitConverter.ToInt32(message, 4);
                            var text = ReadText(message, 8);
                            SearchesSent.Enqueue(text);
                            if (IgnoresSearch(text)) break;
                            foreach (var (peer, _) in _peers.Values)
                                _ = ReplyToSearchAsync(stream, peer, token);
                            break;
                    }
                }
            }
        }
        catch (Exception ex) when (IsClosed(ex))
        {
            // intentional: the client or the test closed the connection.
        }
    }

    private Task AnswerAddressAsync(NetworkStream server, string name)
    {
        var online = _peers.TryGetValue(name, out var found)
            && !(found.Peer.OfflineAfterQuestions is { } limit && PlaceQuestions(name) >= limit);
        var answer = new Message(3).Text(name);
        return WriteToServerClientAsync(server, online
            ? answer.Bytes(1, 0, 0, 127).Int(((IPEndPoint)found.Listener.LocalEndpoint).Port)
            : answer.Bytes(0, 0, 0, 0).Int(0));
    }

    /// <summary>The peer asks the server to have the client connect to it, then hands over its results.</summary>
    private async Task ReplyToSearchAsync(NetworkStream server, FakePeer peer, int searchToken)
    {
        try
        {
            await Task.Delay(peer.ReplyAfter, _stop.Token);
            await peer.ReplyOnce.WaitAsync(_stop.Token);
            var results = new Message().Text(peer.Name).Int(searchToken).Files(peer.Files)
                .Byte(peer.FreeSlot ? 1 : 0).Int(1_000_000).Int(peer.QueueLength).Int(0).Files(peer.LockedFiles);

            // Like a real peer: while the connection of an earlier reply is open, the client keeps using it
            // and doesn't answer a request for a second one.
            if (_openToClient.TryGetValue(peer.Name, out var open))
            {
                await open.WriteAsync(new Message(9).Compressed(results).Framed(), _stop.Token);
                return;
            }

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            await WriteToServerClientAsync(server, new Message(18).Text(peer.Name).Text("P").Bytes(1, 0, 0, 127)
                .Int(((IPEndPoint)listener.LocalEndpoint).Port).Int(Interlocked.Increment(ref _token)).Byte(0));
            using var connection = await listener.AcceptTcpClientAsync(_stop.Token);
            listener.Stop();
            var stream = connection.GetStream();
            await ReadAsync(stream);

            await stream.WriteAsync(new Message(9).Compressed(results).Framed(), _stop.Token);
            _openToClient[peer.Name] = stream;
            try { await ServePeerMessagesAsync(peer, stream); }
            finally { _openToClient.TryRemove(peer.Name, out _); }
        }
        catch (Exception ex) when (IsClosed(ex))
        {
            // intentional: the search or the test ended first.
        }
    }

    private async Task AcceptDirectAsync(FakePeer peer, TcpListener listener)
    {
        try
        {
            while (true)
            {
                var connection = await listener.AcceptTcpClientAsync(_stop.Token);
                _ = ServeDirectAsync(peer, connection);
            }
        }
        catch (Exception ex) when (IsClosed(ex))
        {
            // intentional: the test ended.
        }
    }

    private async Task ServeDirectAsync(FakePeer peer, TcpClient connection)
    {
        using (connection)
        {
            try
            {
                var stream = connection.GetStream();
                await ReadAsync(stream); // who is calling
                await ServePeerMessagesAsync(peer, stream);
            }
            catch (Exception ex) when (IsClosed(ex))
            {
                // intentional: the client or the test closed the connection.
            }
        }
    }

    private async Task ServePeerMessagesAsync(FakePeer peer, NetworkStream stream)
    {
        while (true)
        {
            var message = await ReadAsync(stream);
            switch (BitConverter.ToInt32(message))
            {
                case 40: // may I have this file?
                    var token = BitConverter.ToInt32(message, 8);
                    var file = ReadText(message, 12);
                    await stream.WriteAsync(new Message(41).Int(token).Byte(0).Text(peer.RequestAnswer).Framed(), _stop.Token);
                    if (peer.RequestAnswer == "Queued" && peer.SendAfter is { } wait)
                        _ = OfferFileAsync(stream, file, wait);
                    break;
                case 41: // the client is ready for the file
                    _ = SendFileAsync(peer, BitConverter.ToInt32(message, 4));
                    break;
                case 51: // what is my place?
                    var asked = _questions.AddOrUpdate(peer.Name, 1, (_, count) => count + 1);
                    if (peer.Places.Length > 0)
                    {
                        var place = peer.Places[Math.Min(asked, peer.Places.Length) - 1];
                        await stream.WriteAsync(new Message(44).Text(ReadText(message, 4)).Int(place).Framed(), _stop.Token);
                    }
                    break;
            }
        }
    }

    private async Task OfferFileAsync(NetworkStream stream, string file, TimeSpan wait)
    {
        try
        {
            await Task.Delay(wait, _stop.Token);
            await stream.WriteAsync(new Message(40).Int(1).Int(Interlocked.Increment(ref _token)).Text(file).Long(FileSize).Framed(), _stop.Token);
        }
        catch (Exception ex) when (IsClosed(ex))
        {
            // intentional: the client gave up first.
        }
    }

    private async Task SendFileAsync(FakePeer peer, int token)
    {
        try
        {
            using var connection = new TcpClient();
            await connection.ConnectAsync(IPAddress.Loopback, _clientPort, _stop.Token);
            var stream = connection.GetStream();
            var hello = new Message().Byte(1).Text(peer.Name).Text("F").Int(0);
            await stream.WriteAsync(hello.Framed(), _stop.Token);
            await stream.WriteAsync(BitConverter.GetBytes(token), _stop.Token);
            await stream.ReadExactlyAsync(new byte[8], _stop.Token); // where to start
            await stream.WriteAsync(new byte[FileSize], _stop.Token);
            await stream.ReadAsync(new byte[1], _stop.Token); // the client closes when it has everything
        }
        catch (Exception ex) when (IsClosed(ex))
        {
            // intentional: the client closes the connection when the file is complete.
        }
    }

    private async Task WriteToServerClientAsync(NetworkStream stream, Message message)
    {
        await _serverWrite.WaitAsync(_stop.Token);
        try
        {
            await stream.WriteAsync(message.Framed(), _stop.Token);
        }
        finally
        {
            _serverWrite.Release();
        }
    }

    private async Task<byte[]> ReadAsync(NetworkStream stream)
    {
        var length = new byte[4];
        await stream.ReadExactlyAsync(length, _stop.Token);
        var body = new byte[BitConverter.ToInt32(length)];
        await stream.ReadExactlyAsync(body, _stop.Token);
        return body;
    }

    private static string ReadText(byte[] message, int at)
        => Encoding.UTF8.GetString(message, at + 4, BitConverter.ToInt32(message, at));

    private static bool IsClosed(Exception ex)
        => ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException;

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _server.Stop();
        foreach (var (_, listener) in _peers.Values)
            listener.Stop();
        return ValueTask.CompletedTask;
    }

    /// <summary>One protocol message being written, little-endian with length-prefixed text.</summary>
    private sealed class Message
    {
        private readonly MemoryStream _body = new();

        public Message(int? code = null)
        {
            if (code is { } value) Int(value);
        }

        public Message Int(int value) => Bytes(BitConverter.GetBytes(value));
        public Message Long(long value) => Bytes(BitConverter.GetBytes(value));
        public Message Byte(int value) => Bytes((byte)value);
        public Message Text(string value) => Int(Encoding.UTF8.GetByteCount(value)).Bytes(Encoding.UTF8.GetBytes(value));

        public Message Bytes(params byte[] value)
        {
            _body.Write(value);
            return this;
        }

        public Message Files(string[] names)
        {
            Int(names.Length);
            foreach (var name in names)
            {
                // 200 seconds long; a FLAC of this size has no bitrate, as on the real network.
                Byte(1).Text(name).Long(30_000_000).Text(name.Split('.').Last()).Int(1).Int(1).Int(200);
            }
            return this;
        }

        public Message Compressed(Message inner)
        {
            using var zip = new ZLibStream(_body, CompressionLevel.Fastest, leaveOpen: true);
            zip.Write(inner._body.ToArray());
            return this;
        }

        public byte[] Framed() => [.. BitConverter.GetBytes((int)_body.Length), .. _body.ToArray()];
    }
}
