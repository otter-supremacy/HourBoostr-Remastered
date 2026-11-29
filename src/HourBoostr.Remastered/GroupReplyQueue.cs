using SteamKit2.Internal;

namespace HourBoostr.Remastered;

internal sealed class GroupReplyQueue
{
    private readonly Dictionary<(ulong Group, ulong Room), CChatRoom_IncomingChatMessage_Notification?> pending = [];

    public async Task OfferAsync(CChatRoom_IncomingChatMessage_Notification incoming, Func<CChatRoom_IncomingChatMessage_Notification, Task> reply)
    {
        var room = (incoming.chat_group_id, incoming.chat_id);
        lock (pending)
        {
            if (pending.TryGetValue(room, out var queued))
            {
                if (queued is null || incoming.timestamp > queued.timestamp ||
                    (incoming.timestamp == queued.timestamp && incoming.ordinal > queued.ordinal))
                    pending[room] = incoming;
                return;
            }
            if (pending.Count >= 64) return;
            pending.Add(room, null);
        }

        while (true)
        {
            try { await reply(incoming); }
            catch
            {
                lock (pending) pending.Remove(room);
                throw;
            }

            lock (pending)
            {
                if (pending[room] is not { } next)
                {
                    pending.Remove(room);
                    return;
                }
                incoming = next;
                pending[room] = null;
            }
        }
    }
}
