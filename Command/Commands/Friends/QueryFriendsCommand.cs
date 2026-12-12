using System.Linq;

namespace LobbyService.LocalServer;

public class QueryFriendsCommand : BaseCommand<QueryFriendsRequest>
{
    public override Message Execute(CommandContext ctx, QueryFriendsRequest request)
    {
        return Message.CreateResponse(new QueryFriendsResponse
        {
            // Built from the live connection set: distinct users, never the requester.
            Friends = [.. ctx.LobbyManager.ConnectedMembers
                .Where(m => m != ctx.Sender)
                .GroupBy(m => m.Id)
                .Select(g => g.First().Copy())]
        }, ctx.RequestId);
    }
}