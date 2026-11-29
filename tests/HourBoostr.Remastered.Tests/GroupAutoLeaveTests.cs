using SteamKit2;
using SteamKit2.Internal;
using Xunit;

namespace HourBoostr.Remastered.Tests;

public sealed class GroupAutoLeaveTests
{
    private static readonly DateTimeOffset Started = DateTimeOffset.FromUnixTimeSeconds(1000);

    [Fact]
    public void OnlyNewJoinsWithMatchingAutomaticJoinReceiptsQualify()
    {
        var automatic = Joined(42, 1005);
        var manual = Joined(43, 1005);
        var invitation = Joined(44, 0);
        var changed = Joined(45, 1006);
        var prior = Joined(46, 500);
        var missingDefault = Joined(47, 1005);
        missingDefault.group_summary.default_chat_id = 99;
        var receipts = new Dictionary<ulong, uint> { [42] = 1005, [45] = 1005, [46] = 500, [47] = 1005 };
        bool WasAutoJoined(ulong group, uint joinedAt) => receipts.GetValueOrDefault(group) == joinedAt;
        var check = Assert.Single(GroupAutoLeave.NewAutoJoins(
            [automatic, manual, invitation, changed, prior, missingDefault], Started.AddSeconds(10), WasAutoJoined));
        Assert.Equal(42UL, check.Group);
        Assert.Equal([20UL, 10UL], check.Rooms);
        Assert.Empty(GroupAutoLeave.NewAutoJoins([automatic, automatic], Started.AddSeconds(10), WasAutoJoined));
    }

    [Fact]
    public async Task ASuccessfulHiStopsAfterTheFirstWritableRoom()
    {
        var attempts = new List<(ulong Room, string Text)>();
        var result = await GroupAutoLeave.CheckAsync(new(42, 1005, [20, 10, 30]), (room, text, _) =>
        {
            attempts.Add((room, text));
            return Task.FromResult(room == 20 ? EResult.AccessDenied : EResult.OK);
        }, () => true, default);
        Assert.Equal(GroupPostingResult.Sent, result);
        Assert.Equal(new (ulong, string)[] { (20, "hi"), (10, "hi") }, attempts);
    }

    [Theory]
    [InlineData(EResult.AccessDenied, true)]
    [InlineData(EResult.InsufficientPrivilege, true)]
    [InlineData(EResult.Timeout, false)]
    [InlineData(EResult.RateLimitExceeded, false)]
    [InlineData(EResult.NoConnection, false)]
    [InlineData(EResult.Fail, false)]
    [InlineData(EResult.Busy, false)]
    public async Task OnlyExplicitSendDenialsCanAuthorizeLeaving(EResult final, bool denied)
    {
        var result = await GroupAutoLeave.CheckAsync(new(42, 1005, [20, 10]),
            (room, _, _) => Task.FromResult(room == 20 ? EResult.AccessDenied : final), () => true, default);
        Assert.Equal(denied ? GroupPostingResult.Denied : GroupPostingResult.Unconfirmed, result);
    }

    [Fact]
    public async Task AmbiguousDeliveryIsNeverRetriedInAnotherRoom()
    {
        var tries = 0;
        var result = await GroupAutoLeave.CheckAsync(new(42, 1005, [20, 10]), (_, _, _) =>
        {
            tries++;
            throw new TimeoutException();
        }, () => true, default);
        Assert.Equal(GroupPostingResult.Unconfirmed, result);
        Assert.Equal(1, tries);
    }

    [Fact]
    public async Task UnknownRoomsOrChangedSettingsPreventDeparture()
    {
        var manyRooms = Enumerable.Range(1, 9).Select(room => (ulong)room).ToArray();
        Assert.Equal(GroupPostingResult.Unconfirmed, await GroupAutoLeave.CheckAsync(new(42, 1005, manyRooms),
            (_, _, _) => Task.FromResult(EResult.AccessDenied), () => true, default));
        var enabled = true;
        Assert.Equal(GroupPostingResult.Unconfirmed, await GroupAutoLeave.CheckAsync(new(42, 1005, [20]), (_, _, _) =>
        {
            enabled = false;
            return Task.FromResult(EResult.AccessDenied);
        }, () => enabled, default));
    }

    [Fact]
    public void ChangingMembershipOrAddingARoomInvalidatesAnEarlierDenial()
    {
        var check = new GroupPostingCheck(42, 1005, [20, 10]);
        var group = Joined(42, 1005);
        Assert.True(GroupAutoLeave.IsSameJoin(check, [group]));
        Assert.False(GroupAutoLeave.IsSameJoin(check, [Joined(42, 1010)]));
        group.group_summary.chat_rooms.Add(new() { chat_id = 30 });
        Assert.False(GroupAutoLeave.IsSameJoin(check, [group]));
    }

    private static CChatRoomSummaryPair Joined(ulong group, uint joinedAt)
    {
        var pair = new CChatRoomSummaryPair
        {
            group_summary = new() { chat_group_id = group, default_chat_id = 20 },
            user_chat_group_state = new() { chat_group_id = group, time_joined = joinedAt }
        };
        pair.group_summary.chat_rooms.Add(new() { chat_id = 10 });
        pair.group_summary.chat_rooms.Add(new() { chat_id = 20 });
        return pair;
    }
}
