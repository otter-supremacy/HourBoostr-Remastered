using SteamKit2.Internal;
using Xunit;

namespace HourBoostr.Remastered.Tests;

public sealed class GroupMembershipHistoryTests : IDisposable
{
    private const string Owner = "first-steam-account";
    private const ulong Clan = 103582791429521409;
    private readonly string directory = Path.Combine(Path.GetTempPath(), $"hbr-membership-{Guid.NewGuid():N}");

    private GroupMembershipHistory Open(string profile = "profile") => new(new(directory), profile);

    [Fact]
    public void ManualChatDepartureSurvivesRestartAndKeepsKnownClanAlias()
    {
        var history = Open();
        history.ObserveChats(Owner, [JoinedChat(42)], history.ChatRevision);
        history.ObserveChatChange(Owner, new(ChatId: 42), EChatRoomMemberStateChange.k_EChatRoomMemberStateChange_Parted);
        var restarted = Open();
        Assert.True(restarted.IsBlocked(Owner, new(ChatId: 42)));
        Assert.True(restarted.IsBlocked(Owner, new(ClanId: Clan)));
        Assert.False(restarted.IsBlocked(Owner, new(ChatId: 43)));
        Assert.False(restarted.IsBlocked("second-steam-account", new(ChatId: 42)));
        Assert.False(Open("other-profile").IsBlocked(Owner, new(ChatId: 42)));

        restarted.ObserveChatChange(Owner, new(ChatId: 42), EChatRoomMemberStateChange.k_EChatRoomMemberStateChange_Joined);
        Assert.True(Open().IsBlocked(Owner, new(ChatId: 42)));
    }

    [Fact]
    public void FreshMembershipListDetectsDeparturesWhileOfflineAndIgnoresInvitations()
    {
        var history = Open();
        var invite = JoinedChat(60);
        invite.user_chat_group_state.time_joined = 0;
        history.ObserveChats(Owner, [JoinedChat(42), invite], history.ChatRevision);
        var restarted = Open();
        restarted.ObserveChats(Owner, [], restarted.ChatRevision);
        Assert.True(restarted.IsBlocked(Owner, new(ChatId: 42)));
        Assert.False(restarted.IsBlocked(Owner, new(ChatId: 60)));
    }

    [Fact]
    public void AnInFlightSnapshotCannotUndoNewerMembershipNotifications()
    {
        var history = Open();
        var older = history.ChatRevision;
        history.ObserveChatChange(Owner, new(ChatId: 42), EChatRoomMemberStateChange.k_EChatRoomMemberStateChange_Joined);
        Assert.False(history.ObserveChats(Owner, [], older));
        Assert.False(history.IsBlocked(Owner, new(ChatId: 42)));
        history.ObserveChats(Owner, [], history.ChatRevision);
        Assert.True(history.IsBlocked(Owner, new(ChatId: 42)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CommunityDepartureBlocksKnownClanAndItsLinkedChat(bool incremental)
    {
        var history = Open();
        history.ObserveClans(Owner, new Dictionary<ulong, bool> { [Clan] = true }, incremental: false);
        var updated = incremental ? new Dictionary<ulong, bool> { [Clan] = false } : new();
        history.ObserveClans(Owner, updated, incremental);
        Assert.True(Open().IsBlocked(Owner, SteamGroupIdentity.Chat(JoinedChat(42).group_summary)));
    }

    [Fact]
    public void PostingClaimSurvivesRestartAndIsScopedToTheJoin()
    {
        var history = Open();
        history.ObserveChats(Owner, [JoinedChat(42)], history.ChatRevision);
        Assert.False(history.ClaimPostingCheck(Owner, 42, 1005));
        history.RecordAutomaticChatJoin(Owner, 42, 1005);
        Assert.False(history.ClaimPostingCheck(Owner, 42, 1004));
        Assert.False(history.ClaimPostingCheck("other-owner", 42, 1005));
        Assert.True(Open().ClaimPostingCheck(Owner, 42, 1005));
        Assert.False(Open().ClaimPostingCheck(Owner, 42, 1005));
        Assert.False(Open().ClaimPostingCheck(Owner, 42, 1006));

        var restarted = Open();
        restarted.ObserveChatChange(Owner, new(ChatId: 42), EChatRoomMemberStateChange.k_EChatRoomMemberStateChange_Parted);
        restarted.ObserveChatChange(Owner, new(ChatId: 42), EChatRoomMemberStateChange.k_EChatRoomMemberStateChange_Joined);
        Assert.False(Open().HasAutomaticChatJoin(Owner, 42, 1005));
    }

    private static CChatRoomSummaryPair JoinedChat(ulong group) => new()
    {
        group_summary = new() { chat_group_id = group, clanid = 1 },
        user_chat_group_state = new() { chat_group_id = group, time_joined = 10 }
    };

    public void Dispose() => Directory.Delete(directory, true);
}
