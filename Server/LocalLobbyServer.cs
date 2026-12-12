using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LobbyService.LocalServer;

/// <summary>
/// TCP transport. Every callback (connect, message, disconnect) is raised while holding <see cref="SyncRoot"/>,
/// so the lobby logic above it runs strictly one operation at a time and in a single global order.
/// </summary>
public class LocalLobbyServer : IDisposable
{
    public event Action<TcpClientMessage> OnTcpClientMessage;
    public event Action<Guid> OnTcpClientConnect;
    public event Action<Guid> OnTcpClientDisconnect;

    /// <summary>
    /// Global lock that serializes all lobby state changes and outgoing messages.
    /// </summary>
    public readonly object SyncRoot = new();

    private TcpListener _listener;
    private readonly Dictionary<Guid, TcpClient> _clients = [];
    private readonly Dictionary<Guid, MessageReader> _readers = [];
    private readonly Dictionary<Guid, MessageWriter> _writers = [];
    private readonly Dictionary<Guid, CallbackHandle> _handles = [];

    public async Task RunAsync(int port, CancellationToken token)
    {
        _listener = new TcpListener(IPAddress.Any, port);
        _listener.Start();

        Console.WriteLine($"Server listening on port {port}");

        while (!token.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync().AsCancellable(token);
                HandleTcpConnect(client);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Console.WriteLine($"Accept failed: {ex.Message}"); }
        }

        _listener.Stop();

        Console.WriteLine("Server stopped.");
    }

    public void SendMessage(Guid targetId, Message message)
    {
        lock (SyncRoot)
        {
            if (!_writers.TryGetValue(targetId, out var writer))
            {
                Console.WriteLine($"Could not find a writer for client {targetId}!");
                return;
            }

            writer.Send(message);
        }
    }

    public void Broadcast(List<Guid> receivers, Message message)
    {
        lock (SyncRoot)
        {
            foreach (var receiver in receivers)
            {
                SendMessage(receiver, message);
            }
        }
    }

    /// <summary>
    /// Forcibly closes a client's connection and raises <see cref="OnTcpClientDisconnect"/>.
    /// </summary>
    public void Disconnect(Guid clientId)
    {
        HandleTcpDisconnect(clientId);
    }

    private static void ConfigureKeepAlive(TcpClient client)
    {
        // Detect peers that vanish without a FIN/RST (e.g. a hung or suspended process, or a dropped
        // connection) so they are unregistered instead of lingering in the friends list forever.
        try
        {
            var socket = client.Client;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 5);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 1);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch (Exception e)
        {
            Console.WriteLine($"Could not configure TCP keepalive: {e.Message}");
        }
    }

    private void HandleTcpConnect(TcpClient client)
    {
        if (client == null) return;

        ConfigureKeepAlive(client);

        lock (SyncRoot)
        {
            Guid clientId = Guid.NewGuid();

            _clients[clientId] = client;

            var stream = client.GetStream();

            var handle = new CallbackHandle
            {
                OnMessage = msg => HandleMessage(clientId, msg),
                OnDisconnect = () => HandleTcpDisconnect(clientId)
            };
            _handles[clientId] = handle;

            var writer = new MessageWriter(new StreamWriter(stream, Encoding.UTF8) { AutoFlush = true });
            writer.OnDisconnected += handle.OnDisconnect;
            _writers[clientId] = writer;

            // Register with the lobby layer before the reader starts so no message can arrive for an unknown client.
            OnTcpClientConnect?.Invoke(clientId);

            // Subscribe before starting the read loop so no message or disconnect can be missed.
            var reader = new MessageReader(new StreamReader(stream, Encoding.UTF8), autoStart: false);
            _readers[clientId] = reader;
            reader.OnMessage += handle.OnMessage;
            reader.OnDisconnected += handle.OnDisconnect;
            reader.Start();
        }
    }

    private void HandleMessage(Guid clientId, Message message)
    {
        lock (SyncRoot)
        {
            if (!_clients.ContainsKey(clientId)) return;

            try
            {
                OnTcpClientMessage?.Invoke(new TcpClientMessage { ClientId = clientId, Message = message });
            }
            catch (Exception e)
            {
                // Never let a handler exception escape into the read loop: that would stop reading
                // without ever unregistering the client.
                Console.WriteLine($"Error handling message {message?.Type} from {clientId}: {e}");
            }
        }
    }

    private void HandleTcpDisconnect(Guid clientId)
    {
        lock (SyncRoot)
        {
            if (!_clients.ContainsKey(clientId)) return;

            RemoveTcpClient(clientId);

            try
            {
                OnTcpClientDisconnect?.Invoke(clientId);
            }
            catch (Exception e)
            {
                Console.WriteLine($"Error handling disconnect of {clientId}: {e}");
            }
        }
    }

    private void RemoveTcpClient(Guid id)
    {
        _handles.TryGetValue(id, out var handle);
        _handles.Remove(id);

        if (_writers.Remove(id, out var writer))
        {
            if (handle != null) writer.OnDisconnected -= handle.OnDisconnect;
            writer.Dispose();
        }

        if (_readers.Remove(id, out var reader))
        {
            if (handle != null)
            {
                reader.OnMessage -= handle.OnMessage;
                reader.OnDisconnected -= handle.OnDisconnect;
            }
            reader.Dispose();
        }

        if (_clients.Remove(id, out var client))
        {
            try
            {
                client.Close();
                client.Dispose();
            }
            catch (Exception e)
            {
                Console.WriteLine($"Error closing client {id}: {e.Message}");
            }
        }
    }

    public void Dispose()
    {
        lock (SyncRoot)
        {
            foreach (var clientId in _clients.Keys.ToList()) RemoveTcpClient(clientId);
        }
    }
}
