using SteamKit2.Internal;
using Xunit;

namespace HourBoostr.Remastered.Tests;

public sealed class GroupAutoLeaveTests
{
    private const uint AccountId = 100;

    [Fact]
    public void ChecksOnlyAssignedRolesAndTreatsAnOmittedGrantAsFalse()
    {
        var group = ReadOnlyGroup();
        group.group_summary.role_actions[0].can_chat = true;
        Assert.True(GroupAutoLeave.IsReadOnly(group, AccountId));

        group.group_summary.role_ids.Add(12);
        Assert.False(GroupAutoLeave.IsReadOnly(group, AccountId));
        var role = new CChatRoleActions { role_id = 12 };
        group.group_summary.role_actions.Add(role);
        Assert.True(GroupAutoLeave.IsReadOnly(group, AccountId));
        role.can_chat = true;
        Assert.False(GroupAutoLeave.IsReadOnly(group, AccountId));
        role.can_chat = false;
        Assert.True(GroupAutoLeave.IsReadOnly(group, AccountId));

        group.group_summary.role_ids.Add(group.group_summary.default_role_id);
        Assert.False(GroupAutoLeave.IsReadOnly(group, AccountId));
    }

    [Fact]
    public void SkipsGroupsWithMissingOrConflictingMembershipData()
    {
        var group = ReadOnlyGroup();
        group.group_summary.rank = EChatRoomGroupRank.k_EChatRoomGroupRank_Moderator;
        Assert.False(GroupAutoLeave.IsReadOnly(group, AccountId));
        group.group_summary.rank = EChatRoomGroupRank.k_EChatRoomGroupRank_Member;
        group.group_summary.accountid_owner = AccountId;
        Assert.False(GroupAutoLeave.IsReadOnly(group, AccountId));
        group.group_summary.accountid_owner = AccountId + 1;
        group.user_chat_group_state = null;
        Assert.False(GroupAutoLeave.IsReadOnly(group, AccountId));
        group.user_chat_group_state = new() { time_joined = 10 };
        group.group_summary.role_actions.Add(new() { role_id = 11, can_chat = true });
        Assert.False(GroupAutoLeave.IsReadOnly(group, AccountId));
    }

    [Fact]
    public void AcceptsAnEmptyRoleListOnlyWithARecognizableRoleTable()
    {
        var group = ReadOnlyGroup();
        group.group_summary.role_ids.Clear();
        group.group_summary.rank = EChatRoomGroupRank.k_EChatRoomGroupRank_Default;
        Assert.True(GroupAutoLeave.IsReadOnly(group, AccountId));
        group.group_summary.role_actions.Clear();
        Assert.False(GroupAutoLeave.IsReadOnly(group, AccountId));
    }

    [Fact]
    public void RequiresTwoConfirmedScansAfterAnyMissingEvidence()
    {
        var tracker = new GroupAutoLeave();
        var now = DateTimeOffset.UnixEpoch;
        var readOnly = new HashSet<ulong> { 42 };
        Assert.Null(tracker.Observe(readOnly, now));
        Assert.Null(tracker.Observe(readOnly, now.AddSeconds(15)));
        Assert.Null(tracker.Observe(new HashSet<ulong>(), now.AddSeconds(30)));
        Assert.Null(tracker.Observe(readOnly, now.AddSeconds(60)));
        Assert.Equal(42UL, tracker.Observe(readOnly, now.AddSeconds(90)));
    }

    [Fact]
    public void SendsAtMostOneDepartureAttemptInTenMinutes()
    {
        var tracker = new GroupAutoLeave();
        var now = DateTimeOffset.UnixEpoch;
        Assert.Null(tracker.Observe(new HashSet<ulong> { 42 }, now));
        Assert.Equal(42UL, tracker.Observe(new HashSet<ulong> { 42, 43 }, now.AddSeconds(30)));
        Assert.Null(tracker.Observe(new HashSet<ulong> { 43 }, now.AddMinutes(10)));
        Assert.Equal(43UL, tracker.Observe(new HashSet<ulong> { 43 }, now.AddMinutes(10).AddSeconds(30)));
    }

    private static CChatRoomSummaryPair ReadOnlyGroup()
    {
        var group = new CChatRoomSummaryPair
        {
            group_summary = new()
            {
                chat_group_id = 42,
                rank = EChatRoomGroupRank.k_EChatRoomGroupRank_Member,
                default_role_id = 10
            },
            user_chat_group_state = new() { time_joined = 10 }
        };
        group.group_summary.role_actions.Add(new() { role_id = 10, can_chat = false });
        group.group_summary.role_actions.Add(new() { role_id = 11, can_chat = false });
        group.group_summary.role_ids.Add(11);
        return group;
    }
}
