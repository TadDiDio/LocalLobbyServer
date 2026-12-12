using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LobbyService.LocalServer;

public class Server : IDisposable
{
    private int _port;
    private LobbyManager _lobbyManager;
    private LocalLobbyServer _lobbyServer;
    private Dictionary<Guid, LocalLobbyMember> _clients;

    /// <summary>
    /// Client supplied process identity per connection, used to evict stale connections from the same process.
    /// </summary>
    private Dictionary<Guid, string> _instanceIds;

    public Server(int port)
    {
        _port = port;
        _lobbyServer = new();
        _lobbyManager = new(_lobbyServer);
        _clients = [];
        _instanceIds = [];
    }

    public async Task RunAsync(CancellationToken token)
    {
        _lobbyServer.OnTcpClientConnect += HandleTcpClientConnected;
        _lobbyServer.OnTcpClientDisconnect += HandleTcpClientDisconnected;
        _lobbyServer.OnTcpClientMessage += HandleTcpClientMessage;

        await _lobbyServer.RunAsync(_port, token);
    }

    // All handlers below are invoked by LocalLobbyServer while it holds its global lock.

    private void HandleTcpClientConnected(Guid clientId)
    {
        var member = new LocalLobbyMember(clientId, NameGenerator.New);

        _clients[clientId] = member;
        _lobbyManager.RegisterMember(member);

        Console.WriteLine($"{member} connected");
    }

    private void HandleTcpClientDisconnected(Guid clientId)
    {
        _instanceIds.Remove(clientId);

        if (!_clients.Remove(clientId, out var member)) return;

        _lobbyManager.UnregisterMember(member);

        Console.WriteLine($"{member} disconnected");
    }

    /// <summary>
    /// A process only ever has one live connection. If it reconnects (provider re-initialized, domain reload, ...)
    /// while its old socket was never closed, drop the old connection so it doesn't linger as a ghost user.
    /// </summary>
    private void EvictStaleInstance(Guid clientId, string instanceId)
    {
        if (string.IsNullOrEmpty(instanceId)) return;

        var stale = _instanceIds.Where(kvp => kvp.Key != clientId && kvp.Value == instanceId).Select(kvp => kvp.Key).ToList();

        foreach (var staleId in stale)
        {
            if (_clients.TryGetValue(staleId, out var staleMember))
            {
                Console.WriteLine($"{staleMember} replaced by a new connection from the same process");
            }

            _lobbyServer.Disconnect(staleId);
        }

        _instanceIds[clientId] = instanceId;
    }

    private void HandleTcpClientMessage(TcpClientMessage clientMessage)
    {
        var message = clientMessage.Message;

        if (!_clients.TryGetValue(clientMessage.ClientId, out var sender)) return;

        if (!MessageTypeRegistry.TryGetType(message.Type, out var type))
        {
            _lobbyServer.SendMessage(clientMessage.ClientId, Message.CreateFailure(Error.Serialization, message.RequestId));
            return;
        }

        if (message.Payload.ToObject(type) is not IRequest request)
        {
            _lobbyServer.SendMessage(clientMessage.ClientId, Message.CreateFailure(Error.Serialization, message.RequestId));
            return;
        }

        if (request is ConnectRequest connect)
        {
            EvictStaleInstance(clientMessage.ClientId, connect.InstanceId);
        }

        if (!CommandRegistry.TryGet(request, out var command))
        {
            Console.WriteLine($"No command can handle request with type '{message.Type}'");
            return;
        }

        var context = new CommandContext
        {
            LobbyManager = _lobbyManager,
            Sender = sender,
            RequestId = message.RequestId
        };

        Message response;
        try
        {
            response = command.Execute(context);
        }
        catch (Exception e)
        {
            Console.WriteLine($"Command {message.Type} from {sender} failed: {e}");
            response = Message.CreateFailure(Error.Unknown, message.RequestId);
        }

        // Sent while still holding the global lock: the response is queued on this client's writer before any
        // event caused by a later operation, so a joiner always sees its EnterResponse followed by every
        // event that happened after its snapshot.
        _lobbyServer.SendMessage(clientMessage.ClientId, response);
    }


    public void Dispose()
    {
        if (_lobbyServer != null)
        {
            _lobbyServer.OnTcpClientConnect -= HandleTcpClientConnected;
            _lobbyServer.OnTcpClientDisconnect -= HandleTcpClientDisconnected;
            _lobbyServer.OnTcpClientMessage -= HandleTcpClientMessage;
            _lobbyServer.Dispose();
        }
    }
}
