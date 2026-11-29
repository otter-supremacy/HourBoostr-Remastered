using SteamKit2;
using SteamKit2.Internal;

namespace HourBoostr.Remastered;

internal enum GroupPostingResult { Sent, Denied, Unconfirmed }
internal sealed record GroupPostingCheck(ulong Group, uint JoinedAt, ulong[] Rooms);

internal sealed class GroupAutoLeave
{
    private const int MaxRoomChecks = 8;
    private DateTimeOffset? connection;
    private long? enabledAfter;

    public void Configure(bool enabled, DateTimeOffset? connectedSince, DateTimeOffset now)
    {
        if (!enabled || connectedSince is null) enabledAfter = null;
        else if (connection != connectedSince || enabledAfter is null) enabledAfter = now.ToUnixTimeSeconds();
        connection = connectedSince;
    }

    public IEnumerable<GroupPostingCheck> NewJoins(IEnumerable<CChatRoomSummaryPair> groups, DateTimeOffset now)
    {
        if (enabledAfter is not long after) return [];
        return groups.Where(group => group.group_summary is not null).GroupBy(group => group.group_summary.chat_group_id)
            .Where(group => group.Count() == 1).Select(group => Describe(group.First())).OfType<GroupPostingCheck>()
            .Where(group => group.JoinedAt > after && group.JoinedAt <= now.AddSeconds(5).ToUnixTimeSeconds())
            .OrderBy(group => group.JoinedAt).ThenBy(group => group.Group);
    }

    private static GroupPostingCheck? Describe(CChatRoomSummaryPair group)
    {
        if (group.group_summary is not { chat_group_id: > 0, default_chat_id: > 0, disabled: false } summary ||
            group.user_chat_group_state is not { time_joined: > 0 } membership ||
            membership.chat_group_id != 0 && membership.chat_group_id != summary.chat_group_id ||
            summary.chat_rooms.Any(room => room.chat_id == 0))
            return null;
        var rooms = summary.chat_rooms.Select(room => room.chat_id).Distinct().Order().ToArray();
        if (!rooms.Contains(summary.default_chat_id)) return null;
        return new(summary.chat_group_id, membership.time_joined,
            [summary.default_chat_id, .. rooms.Where(room => room != summary.default_chat_id)]);
    }

    public static bool IsSameJoin(GroupPostingCheck check, IEnumerable<CChatRoomSummaryPair> groups)
    {
        var matches = groups.Where(group => group.group_summary?.chat_group_id == check.Group).Take(2).ToArray();
        return matches.Length == 1 && Describe(matches[0]) is { } current && current.JoinedAt == check.JoinedAt &&
            current.Rooms.SequenceEqual(check.Rooms);
    }

    public static async Task<GroupPostingResult> CheckAsync(GroupPostingCheck check,
        Func<ulong, string, CancellationToken, Task<EResult>> send, Func<bool> canCheck, CancellationToken token)
    {
        foreach (var room in check.Rooms.Take(MaxRoomChecks))
        {
            if (token.IsCancellationRequested || !canCheck()) return GroupPostingResult.Unconfirmed;
            EResult result;
            try { result = await send(room, "hi", token); }
            catch (Exception error) when (error is TimeoutException or OperationCanceledException or HttpRequestException)
            { return GroupPostingResult.Unconfirmed; }
            if (result == EResult.OK) return GroupPostingResult.Sent;
            if (result is not (EResult.AccessDenied or EResult.InsufficientPrivilege))
                return GroupPostingResult.Unconfirmed;
        }
        return check.Rooms.Length is > 0 and <= MaxRoomChecks && canCheck()
            ? GroupPostingResult.Denied : GroupPostingResult.Unconfirmed;
    }
}
