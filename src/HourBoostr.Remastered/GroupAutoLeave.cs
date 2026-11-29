using SteamKit2.Internal;

namespace HourBoostr.Remastered;

internal sealed class GroupAutoLeave
{
    private static readonly TimeSpan ConfirmationDelay = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan AttemptInterval = TimeSpan.FromMinutes(10);
    private readonly Dictionary<ulong, DateTimeOffset> firstSeen = new();
    private DateTimeOffset nextAttempt;

    public static bool IsReadOnly(CChatRoomSummaryPair group, uint accountId)
    {
        var summary = group.group_summary;
        if (group.user_chat_group_state is not { time_joined: > 0 } || summary is null ||
            summary.chat_group_id == 0 || summary.disabled || accountId == 0 || summary.accountid_owner == accountId ||
            summary.rank is not (EChatRoomGroupRank.k_EChatRoomGroupRank_Default or EChatRoomGroupRank.k_EChatRoomGroupRank_Viewer or
                EChatRoomGroupRank.k_EChatRoomGroupRank_Guest or EChatRoomGroupRank.k_EChatRoomGroupRank_Member))
            return false;

        // Steam checks the member's assigned roles. The default role is only effective if assigned.
        var actions = summary.role_actions.ToLookup(role => role.role_id);
        if (summary.role_ids.Count == 0)
            return summary.default_role_id != 0 && actions[summary.default_role_id].Count() == 1;

        foreach (var roleId in summary.role_ids.Distinct())
        {
            var role = actions[roleId].FirstOrDefault();
            if (roleId == 0 || role is null || actions[roleId].Skip(1).Any() || role.can_chat)
                return false;
        }
        return true;
    }

    public ulong? Observe(IReadOnlySet<ulong> readOnlyGroups, DateTimeOffset now)
    {
        foreach (var group in firstSeen.Keys.Where(group => !readOnlyGroups.Contains(group)).ToArray())
            firstSeen.Remove(group);
        foreach (var group in readOnlyGroups)
            firstSeen.TryAdd(group, now);

        if (now < nextAttempt) return null;
        foreach (var (group, firstConfirmed) in firstSeen)
        {
            if (now - firstConfirmed < ConfirmationDelay) continue;
            firstSeen.Remove(group);
            nextAttempt = now + AttemptInterval;
            return group;
        }
        return null;
    }

    public void ClearEvidence() => firstSeen.Clear();
}
