using SteamKit2;
using SteamKit2.Internal;
using EChatRoomMemberStateChange = SteamKit2.Internal.EChatRoomMemberStateChange;

namespace HourBoostr.Remastered;

internal readonly record struct SteamGroupIdentity(ulong ChatId = 0, ulong ClanId = 0)
{
    public static SteamGroupIdentity Chat(CChatRoom_GetChatRoomGroupSummary_Response summary) => new(summary.chat_group_id,
        summary.clanid == 0 ? 0 : new SteamID(summary.clanid, EUniverse.Public, EAccountType.Clan).ConvertToUInt64());
}

internal sealed class GroupMembershipHistory(DataStore store, string accountId)
{
    private sealed class Membership
    {
        public Dictionary<ulong, ulong> JoinedChats { get; init; } = [];
        public HashSet<ulong> JoinedClans { get; init; } = [];
        public HashSet<ulong> DepartedChats { get; init; } = [];
        public HashSet<ulong> DepartedClans { get; init; } = [];
        public Dictionary<ulong, uint> PostingChecks { get; init; } = [];
        public Dictionary<ulong, uint> AutomaticChatJoins { get; init; } = [];
    }

    internal static string FileName(string accountId) => $"group-membership-{accountId}.json";
    private readonly object gate = new();
    private readonly string file = FileName(accountId);
    private Dictionary<string, Membership>? accounts;
    private bool dirty;
    private long chatRevision;

    private Membership For(string owner)
    {
        accounts ??= store.Read<Dictionary<string, Membership>>(file) ?? new();
        if (!accounts.TryGetValue(owner, out var membership)) accounts[owner] = membership = new();
        return membership;
    }

    public bool IsBlocked(string owner, SteamGroupIdentity group)
    {
        lock (gate)
        {
            var membership = For(owner);
            Save();
            return membership.DepartedChats.Contains(group.ChatId) || membership.DepartedClans.Contains(group.ClanId);
        }
    }

    public long ChatRevision { get { lock (gate) return chatRevision; } }

    public void RecordAutomaticChatJoin(string owner, ulong group, uint joinedAt)
    {
        lock (gate)
        {
            if (group == 0 || joinedAt == 0) return;
            var joins = For(owner).AutomaticChatJoins;
            joins[group] = joinedAt;
            foreach (var stale in joins.Where(join => (long)join.Value < (long)joinedAt - 300).Select(join => join.Key).ToArray())
                joins.Remove(stale);
            dirty = true;
            Save();
        }
    }

    public bool HasAutomaticChatJoin(string owner, ulong group, uint joinedAt)
    {
        lock (gate)
            return joinedAt > 0 && For(owner).AutomaticChatJoins.GetValueOrDefault(group) == joinedAt;
    }

    public bool ClaimPostingCheck(string owner, ulong group, uint joinedAt)
    {
        lock (gate)
        {
            var membership = For(owner);
            if (joinedAt == 0 || !membership.JoinedChats.ContainsKey(group) ||
                membership.AutomaticChatJoins.GetValueOrDefault(group) != joinedAt ||
                membership.PostingChecks.GetValueOrDefault(group) >= joinedAt) return false;
            membership.PostingChecks[group] = joinedAt;
            dirty = true;
            Save();
            return true;
        }
    }

    public bool HasJoinedChatForClan(string owner, ulong clan)
    {
        lock (gate) return For(owner).JoinedChats.ContainsValue(clan);
    }

    public bool ObserveChats(string owner, IEnumerable<CChatRoomSummaryPair> groups, long requestedAtRevision)
    {
        var joined = groups.Where(group => group.user_chat_group_state is { time_joined: > 0 } &&
                group.group_summary is { chat_group_id: > 0 }).Select(group => SteamGroupIdentity.Chat(group.group_summary)).ToArray();
        var keys = joined.Select(group => group.ChatId).ToHashSet();
        lock (gate)
        {
            if (chatRevision != requestedAtRevision) return false;
            var membership = For(owner);
            foreach (var chat in membership.JoinedChats.Keys.Where(id => !keys.Contains(id)).ToArray())
                MarkChatDeparture(membership, new(ChatId: chat));
            foreach (var chat in joined) MarkChatJoined(membership, chat);
            Save();
            return true;
        }
    }

    public void ObserveChatChange(string owner, SteamGroupIdentity group, EChatRoomMemberStateChange action)
    {
        if (group.ChatId == 0) return;
        lock (gate)
        {
            var membership = For(owner);
            if (action == EChatRoomMemberStateChange.k_EChatRoomMemberStateChange_Joined)
                MarkChatJoined(membership, group);
            else if (action == EChatRoomMemberStateChange.k_EChatRoomMemberStateChange_Parted)
                MarkChatDeparture(membership, group);
            Save();
        }
    }

    public void ObserveClans(string owner, IReadOnlyDictionary<ulong, bool> relationships, bool incremental)
    {
        lock (gate)
        {
            var membership = For(owner);
            foreach (var (clan, joined) in relationships)
            {
                if (joined) dirty |= membership.JoinedClans.Add(clan);
                else MarkClanDeparture(membership, clan);
            }
            if (!incremental)
                foreach (var clan in membership.JoinedClans.Where(clan => !relationships.ContainsKey(clan)).ToArray())
                    MarkClanDeparture(membership, clan);
            Save();
        }
    }

    private void MarkChatJoined(Membership membership, SteamGroupIdentity group)
    {
        if (membership.JoinedChats.TryGetValue(group.ChatId, out var previous) && (group.ClanId == 0 || previous == group.ClanId)) return;
        membership.JoinedChats[group.ChatId] = group.ClanId;
        ChatChanged();
    }

    private void MarkChatDeparture(Membership membership, SteamGroupIdentity group)
    {
        var changed = membership.JoinedChats.Remove(group.ChatId, out var clan);
        changed |= membership.AutomaticChatJoins.Remove(group.ChatId);
        changed |= membership.DepartedChats.Add(group.ChatId);
        if (clan != 0) changed |= membership.DepartedClans.Add(clan);
        if (group.ClanId != 0) changed |= membership.DepartedClans.Add(group.ClanId);
        if (changed) ChatChanged();
    }

    private void MarkClanDeparture(Membership membership, ulong clan)
    {
        if (!membership.JoinedClans.Remove(clan)) return;
        membership.DepartedClans.Add(clan);
        dirty = true;
    }

    private void ChatChanged()
    {
        chatRevision++;
        dirty = true;
    }

    private void Save()
    {
        if (!dirty) return;
        store.Write(file, accounts);
        dirty = false;
    }
}
