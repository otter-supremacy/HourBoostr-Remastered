using SteamKit2;
using SteamKit2.Internal;
using Xunit;

namespace HourBoostr.Remastered.Tests;

public sealed class GroupAutoLeaveTests
{
    private static readonly DateTimeOffset Started = DateTimeOffset.FromUnixTimeSeconds(1000);

    [Fact]
    public void ScansOnlyNewConfirmedJoinsAfterOptIn()
    {
        var tracker = new GroupAutoLeave();
        var old = Joined(42, 995);
        var fresh = Joined(43, 1005);
        var invitation = Joined(44, 0);
        var noDefault = Joined(45, 1005);
        noDefault.group_summary.default_chat_id = 99;
        Assert.Empty(tracker.NewJoins([old, fresh], Started.AddSeconds(10)));
        tracker.Configure(true, Started, Started);
        tracker.Configure(true, Started, Started.AddSeconds(2));
        var check = Assert.Single(tracker.NewJoins([old, fresh, invitation, noDefault], Started.AddSeconds(10)));
        Assert.Equal(43UL, check.Group);
        Assert.Equal([20UL, 10UL], check.Rooms);
        Assert.Empty(tracker.NewJoins([fresh, fresh], Started.AddSeconds(10)));
    }

    [Fact]
    public void ReconnectAndReenableDoNotProbeExistingMemberships()
    {
        var tracker = new GroupAutoLeave();
        tracker.Configure(true, Started, Started);
        var group = Joined(42, 1005);
        Assert.Single(tracker.NewJoins([group], Started.AddSeconds(6)));
        tracker.Configure(false, Started, Started.AddSeconds(7));
        tracker.Configure(true, Started, Started.AddSeconds(8));
        Assert.Empty(tracker.NewJoins([group], Started.AddSeconds(10)));
        tracker.Configure(true, Started.AddSeconds(12), Started.AddSeconds(12));
        Assert.Empty(tracker.NewJoins([Joined(43, 1010)], Started.AddSeconds(20)));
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
