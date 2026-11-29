using System.Diagnostics;
using System.Xml.Linq;
using QRCoder;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.Internal;
using CommunityClient = SteamKit2.WebUI.Internal.Community;
using SteamKit2.WebUI.Internal;
using EChatRoomMemberStateChange = SteamKit2.Internal.EChatRoomMemberStateChange;

namespace HourBoostr.Remastered;

public sealed class SteamSession : IAsyncDisposable
{
    private readonly DataStore store;
    private readonly SecretVault vault;
    private readonly EventLog events;
    private readonly SteamClient client;
    private readonly SteamUser user;
    private readonly SteamFriends friends;
    private readonly SteamApps apps;
    private readonly Player player;
    private readonly FriendMessages messages;
    private readonly ChatRoom groupChat;
    private readonly GroupReplyGate groupReplyGate = new();
    private readonly GroupReplyQueue groupReplyQueue = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(ulong Group, ulong Room), uint> groupMessageTimes = new();
    private volatile (ulong Group, ulong Room, uint Updated)[] groupRoomActivity = [];
    private readonly GroupPresetGuard groupPresetGuard;
    private readonly CommunityClient community;
    private readonly ProfileComments profileComments;
    private readonly SemaphoreSlim profileCommentPoll = new(1, 1);
    private DateTimeOffset nextProfileCommentCheck;
    private volatile string profileCommentStatus = "Waiting for Steam";
    private readonly GroupRegulars groupRegulars;
    private readonly GroupAutoJoin autoJoin;
    private readonly GroupMembershipHistory groupMembership;
    private readonly SteamGroupJoin groupTransport;
    private readonly GroupLeaveBatch groupLeaveBatch = new();
    private readonly SemaphoreSlim groupDeparture = new(1, 1);
    private readonly HashSet<ulong> pendingClans = [];
    private DateTimeOffset nextPendingClanSweep;
    private volatile RegularGroup[] regularGroups = [];
    private volatile bool friendsReady;
    private volatile bool clanMembershipReady;
    private readonly SemaphoreSlim groupSync = new(1, 1);
    private DateTimeOffset nextPostingCheck;
    private DateTimeOffset? chatMembershipSession;
    private DateTimeOffset nextGroupSync;
    private bool groupsActive;
    private int lastGroupCount = -1;
    private DateTimeOffset nextGroupDiagnostic;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, string> localAccounts = new();
    private readonly CallbackManager callbacks;
    private readonly CancellationTokenSource stop = new();
    private readonly object gate = new();
    private readonly SemaphoreSlim healthCheck = new(1, 1);
    private int retryFailures;
    private string disconnectReason = "transport_interrupted";
    private DateTimeOffset retryNotBefore;
    private DateTimeOffset onlineSince;
    private readonly SemaphoreSlim networkCheck = new(1, 1);
    private static readonly AutomaticReplyTracker automaticReplies = new();
    private readonly ReplyGate aiReplyGate = new();
    private readonly PrivateReplyQueue aiReplyQueue = new();
    private readonly ReplyGate presetReplyGate = new();
    private readonly FriendRequestGate friendRequestGate = new();
    private readonly FriendWelcomeGate friendWelcomeGate;
    private readonly HashSet<ulong> pendingFriends = new();
    private readonly HashSet<ulong> acceptingFriends = new();
    private readonly HashSet<string> protectedNames;
    private readonly AccountView view;
    private AccountStatistics statistics;
    private readonly string id;
    private Task? callbackPump;
    private string? password;
    private string method = "saved";
    private string loginName;
    private DashboardAuthenticator authenticator;
    private bool signingIn;
    private bool needsAuth;
    private bool disposed;
    private bool accountInfoReady;
    private DateTimeOffset reconnectAt = DateTimeOffset.MaxValue;
    private DateTimeOffset lastTick = DateTimeOffset.UtcNow;
    private DateTimeOffset nextProbe = DateTimeOffset.MaxValue;
    private DateTimeOffset nextSave = DateTimeOffset.UtcNow.AddMinutes(1);
    private DateTimeOffset nextPresence = DateTimeOffset.MinValue;
    private DateTimeOffset lastRotation = DateTimeOffset.UtcNow;
    private DateTimeOffset nextReassert = DateTimeOffset.MinValue;
    private (string Status, string Badge)? lastPresence;
    private string? lastCustomDisplay;
    private List<uint> chosen = [];
    public DateTimeOffset LastPumpUtc { get; private set; } = DateTimeOffset.UtcNow;

    public SteamSession(AccountSettings config, DataStore store, SecretVault vault, EventLog events, IEnumerable<string> protectedNames, LoginRequest? login = null)
    {
        this.store = store; this.vault = vault; this.events = events; id = config.Id;
        friendWelcomeGate = new(store, id);
        groupPresetGuard = new(store, id);
        groupRegulars = new(store, id);
        profileComments = new(store, id);
        this.protectedNames = new(protectedNames, StringComparer.OrdinalIgnoreCase);
        loginName = login?.LoginName?.Trim() ?? config.LoginName;
        if (this.protectedNames.Contains(loginName)) throw new ArgumentException("This account is protected from use in this installation.");
        if (login is not null) { method = login.Method; password = login.Password; }
        statistics = store.Read<AccountStatistics>($"statistics-{id}.json") ?? new();
        statistics.SessionSeconds = 0;
        client = new SteamClient(SteamConfiguration.Create(b => b.WithProtocolTypes(ProtocolTypes.WebSocket | ProtocolTypes.Tcp).WithConnectionTimeout(TimeSpan.FromSeconds(15))));
        callbacks = new(client);
        user = client.GetHandler<SteamUser>()!; friends = client.GetHandler<SteamFriends>()!; apps = client.GetHandler<SteamApps>()!;
        var unified = client.GetHandler<SteamUnifiedMessages>()!;
        player = unified.CreateService<Player>(); messages = unified.CreateService<FriendMessages>();
        groupChat = unified.CreateService<ChatRoom>();
        community = unified.CreateService<CommunityClient>();
        groupMembership = new(store, id);
        groupTransport = new SteamGroupJoin(client, friends, groupChat, () => vault.Get(id)?.RefreshToken,
            IsGroupOwnerConnected, owner => JoinSettings(owner) is { Enabled: true }, () => nextGroupSync = DateTimeOffset.MinValue,
            groupMembership, () => clanMembershipReady,
            () => store.Account(id) is { Enabled: true, GroupReplies.CheckPostingOnJoin: true });
        autoJoin = new(store, id, JoinSettings, groupTransport.Resolve,
            (message, count, token) => AiReplyService.For(store).InterpretGroupInviteAsync(id, message, count, token),
            stop.Token, groupMembership);
        callbacks.SubscribeServiceNotification<ChatRoomClient, CChatRoom_IncomingChatMessage_Notification>(notification =>
            _ = DispatchGroupReplyAsync(notification.Body));
        callbacks.SubscribeServiceNotification<ChatRoomClient, ChatRoomClient_NotifyChatGroupUserStateChanged_Notification>(notification =>
        {
            var change = notification.Body;
            var group = change.group_summary is { } summary && summary.chat_group_id == change.chat_group_id
                ? SteamGroupIdentity.Chat(summary) : new(ChatId: change.chat_group_id);
            ObserveGroupChange(group, change.user_action);
        });
        callbacks.SubscribeServiceNotification<ChatRoomClient, CChatRoom_MemberStateChange_Notification>(notification =>
        {
            var invite = notification.Body;
            var self = client.SteamID;
            if (self is null || invite.chat_group_id == 0 || invite.member?.accountid != self.AccountID) return;
            if (invite.change != EChatRoomMemberStateChange.k_EChatRoomMemberStateChange_Invited)
            {
                ObserveGroupChange(new(ChatId: invite.chat_group_id), invite.change);
                return;
            }
            var owner = self.ConvertToUInt64().ToString();
            if (GroupAutoJoin.Allows(JoinSettings(owner), JoinSource.Direct))
                autoJoin.Submit(owner, JoinSource.Direct, new(GroupKind.ChatInvite, invite.chat_group_id.ToString()));
        });
        view = new() { Id = id, Label = config.Label, HasSavedSession = vault.Get(id) is not null, LibraryCount = statistics.Games.Count };
        authenticator = new((state, message) => Change(state, message), stop.Token);
        callbacks.Subscribe<SteamClient.ConnectedCallback>(callback => { _ = ConnectedAsync(); });
        callbacks.Subscribe<SteamClient.DisconnectedCallback>(Disconnected);
        callbacks.Subscribe<SteamUser.LoggedOnCallback>(LoggedOn);
        callbacks.Subscribe<SteamUser.LoggedOffCallback>(callback =>
        {
            if (callback.Result != EResult.OK) { disconnectReason = callback.Result.ToString(); if (callback.Result == EResult.RateLimitExceeded) retryNotBefore = DateTimeOffset.UtcNow.AddMinutes(5); events.Add("warning", id, "Steam logged off: " + callback.Result); lock (gate) view.LoggedIn = false; client.Disconnect(); }
        });
        callbacks.Subscribe<SteamUser.AccountInfoCallback>(_ => { accountInfoReady = true; ApplyPresence(store.Account(id)); });
        callbacks.Subscribe<SteamUser.PlayingSessionStateCallback>(callback => { lock (gate) view.PlayingElsewhere = callback.PlayingBlocked; });
        callbacks.SubscribeServiceNotification<FriendMessagesClient, CFriendMessages_IncomingMessage_Notification>(notification => _ = ReplyAsync(notification.Body.steamid_friend, notification.Body.chat_entry_type, notification.Body.local_echo, notification.Body.message, notification.Body.message_no_bbcode, unified: true));
        callbacks.Subscribe<SteamFriends.FriendMsgCallback>(message => _ = ReplyAsync(message.Sender.ConvertToUInt64(), (int)message.EntryType, false, message.Message ?? ""));
        callbacks.Subscribe<SteamFriends.FriendsListCallback>(callback =>
        {
            var clans = new Dictionary<ulong, bool>();
            lock (gate)
            {
                if (!callback.Incremental) { pendingFriends.Clear(); pendingClans.Clear(); friendsReady = true; }
                foreach (var friend in callback.FriendList)
                {
                    var steamId = friend.SteamID.ConvertToUInt64();
                    if (friend.SteamID.AccountType == EAccountType.Individual && friend.Relationship == EFriendRelationship.RequestRecipient) pendingFriends.Add(steamId);
                    else pendingFriends.Remove(steamId);
                    if (!GroupInvitation.IsClan(steamId)) continue;
                    clans[steamId] = (EClanRelationship)friend.Relationship == EClanRelationship.Member;
                    if ((EClanRelationship)friend.Relationship == EClanRelationship.Invited) pendingClans.Add(steamId);
                    else pendingClans.Remove(steamId);
                }
            }
            if (client.SteamID is { } self)
            {
                try
                {
                    groupMembership.ObserveClans(self.ConvertToUInt64().ToString(), clans, callback.Incremental);
                    if (!callback.Incremental) clanMembershipReady = true;
                }
                catch (Exception error) when (IsMembershipStorageError(error))
                {
                    clanMembershipReady = false;
                    events.Add("warning", id, "Could not save Steam Community group membership history.");
                }
            }
            if (callback.Incremental)
                QueueClanInvites(callback.FriendList.Where(entry => (EClanRelationship)entry.Relationship == EClanRelationship.Invited)
                    .Select(entry => entry.SteamID.ConvertToUInt64()).Where(GroupInvitation.IsClan));
            else QueuePendingClanInvites();
        });
        callbacks.Subscribe<SteamFriends.FriendAddedCallback>(callback =>
        {
            lock (gate)
            {
                if (!acceptingFriends.Remove(callback.SteamID.ConvertToUInt64())) return;
                if (callback.Result == EResult.OK) pendingFriends.Remove(callback.SteamID.ConvertToUInt64());
            }
            events.Add(callback.Result == EResult.OK ? "info" : "warning", id, callback.Result == EResult.OK ? "Accepted an incoming friend request." : "Steam could not accept an incoming friend request: " + callback.Result);
            if (callback.Result == EResult.OK) _ = SendFriendWelcomeAsync(callback.SteamID.ConvertToUInt64());
        });
    }

    private AutoJoinSettings? JoinSettings(string owner)
    {
        if (groupLeaveBatch.Running || !IsGroupOwnerConnected(owner)) return null;
        return store.Account(id) is { Enabled: true } config ? config.AutoJoinGroups : null;
    }

    private bool IsGroupOwnerConnected(string owner)
    {
        lock (gate) return view.LoggedIn && !stop.IsCancellationRequested && client.IsConnected &&
            client.SteamID?.ConvertToUInt64().ToString() == owner;
    }

    private void QueueClanInvites(IEnumerable<ulong> invites)
    {
        var owner = client.SteamID?.ConvertToUInt64().ToString();
        if (owner is null || !GroupAutoJoin.Allows(JoinSettings(owner), JoinSource.Direct)) return;
        foreach (var invite in invites)
            autoJoin.Submit(owner, JoinSource.Direct, new(GroupKind.ClanInvite, invite.ToString()));
    }

    private static bool IsMembershipStorageError(Exception error) =>
        error is IOException or System.Text.Json.JsonException or UnauthorizedAccessException;

    private void ObserveGroupChange(SteamGroupIdentity group, EChatRoomMemberStateChange action)
    {
        if (stop.IsCancellationRequested || client.SteamID is not { } self || group.ChatId == 0 || action is not
            (EChatRoomMemberStateChange.k_EChatRoomMemberStateChange_Joined or EChatRoomMemberStateChange.k_EChatRoomMemberStateChange_Parted)) return;
        try { groupMembership.ObserveChatChange(self.ConvertToUInt64().ToString(), group, action); }
        catch (Exception error) when (IsMembershipStorageError(error))
        { events.Add("warning", id, "Could not save Steam chat group membership history."); }
        nextGroupSync = DateTimeOffset.MinValue;
    }

    private void QueuePendingClanInvites()
    {
        ulong[] invites;
        lock (gate) invites = pendingClans.ToArray();
        QueueClanInvites(invites);
    }

    public void Start()
    {
        callbackPump = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                try { callbacks.RunWaitCallbacks(TimeSpan.FromMilliseconds(100)); LastPumpUtc = DateTimeOffset.UtcNow; }
                catch (Exception error) { events.Add("warning", id, "Steam callback processing failed: " + error.GetType().Name); }
            }
        });
        if (method != "saved" || vault.Get(id) is not null) Connect();
    }
    public AccountView Snapshot()
    {
        lock (gate)
        {
            view.Label = store.Account(id)?.Label ?? view.Label;
            view.LibraryCount = statistics.Games.Count; view.SessionSeconds = statistics.SessionSeconds;
            view.TotalIdleSeconds = statistics.Games.Values.Sum(x => x.IdleSeconds);
            view.LastLibrarySync = statistics.LastLibrarySync;
            view.GroupJoinActivity = autoJoin.History(view.SteamId);
            return JsonDefaults.Clone(view);
        }
    }
    public AccountStatistics Statistics() { lock (gate) return JsonDefaults.Clone(statistics); }
    public string? ObserveFriendGame(ulong steamId)
    {
        var target = new SteamID(steamId);
        if (!client.IsConnected || friends.GetFriendRelationship(target) != EFriendRelationship.Friend) return null;
        var title = friends.GetFriendGamePlayedName(target);
        return string.IsNullOrWhiteSpace(title) ? null : title;
    }
    public bool SubmitGuard(string code) => authenticator.Submit(code);
    public void Reselect() { lock (gate) { chosen = []; lastRotation = DateTimeOffset.MinValue; } }
    private void Change(string state, string message)
    {
        lock (gate) { view.State = state; view.Detail = message; view.AuthPrompt = state.StartsWith("waiting_") ? message : null; }
    }
    private void Connect()
    {
        if (disposed || stop.IsCancellationRequested || needsAuth) return;
        if (DateTimeOffset.UtcNow < retryNotBefore) { reconnectAt = retryNotBefore; return; }
        reconnectAt = DateTimeOffset.MaxValue; accountInfoReady = false; lastPresence = null; lastCustomDisplay = null; nextReassert = DateTimeOffset.MinValue;
        Change("connecting", "Connecting to Steam…"); client.Connect();
    }
    private async Task ConnectedAsync()
    {
        if (signingIn || stop.IsCancellationRequested) return;
        signingIn = true;
        lock (gate) view.Connected = true;
        try
        {
            var saved = method == "saved" ? vault.Get(id) : null;
            SessionSecret secret;
            if (saved is not null) secret = saved;
            else
            {
                if (method == "saved") { AuthenticationRequired("No saved session. Sign in to continue."); return; }
                var details = new AuthSessionDetails { IsPersistentSession = true, Authenticator = authenticator, DeviceFriendlyName = "HourBoostr Remastered by Otter" };
                AuthPollResult result;
                if (method == "qr")
                {
                    var session = await client.Authentication.BeginAuthSessionViaQRAsync(details);
                    void RefreshQr()
                    {
                        using var generator = new QRCodeGenerator();
                        using var data = generator.CreateQrCode(session.ChallengeURL, QRCodeGenerator.ECCLevel.M);
                        using var qr = new SvgQRCode(data);
                        lock (gate) view.QrSvg = qr.GetGraphic(5);
                        Change("waiting_qr", "Scan this QR code using Steam Mobile and approve the sign-in.");
                    }
                    session.ChallengeURLChanged = RefreshQr; RefreshQr();
                    result = await session.PollingWaitForResultAsync(stop.Token);
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(loginName) || string.IsNullOrEmpty(password)) throw new ArgumentException("Enter your Steam login name and password.");
                    Change("authenticating", "Submitting your sign-in to Steam…");
                    details.Username = loginName; details.Password = password;
                    details.GuardData = vault.Get(id)?.GuardData;
                    var session = await client.Authentication.BeginAuthSessionViaCredentialsAsync(details);
                    result = await session.PollingWaitForResultAsync(stop.Token);
                }
                stop.Token.ThrowIfCancellationRequested();
                if (protectedNames.Contains(result.AccountName)) throw new ArgumentException("This account is protected from use in this installation.");
                secret = new(result.AccountName, result.RefreshToken, result.NewGuardData);
                lock (gate)
                {
                    if (disposed) return;
                    stop.Token.ThrowIfCancellationRequested();
                    vault.Save(id, secret);
                    var config = store.Account(id) ?? throw new KeyNotFoundException("Account was removed during sign-in.");
                    config.LoginName = result.AccountName; store.Save(config); method = "saved";
                }
            }
            password = null; loginName = secret.LoginName;
            lock (gate) { view.QrSvg = null; view.AuthPrompt = null; view.HasSavedSession = true; }
            Change("authenticating", "Opening your Steam session…");
            user.LogOn(new SteamUser.LogOnDetails
            {
                Username = secret.LoginName, AccessToken = secret.RefreshToken,
                ShouldRememberPassword = true, ChatMode = SteamUser.ChatMode.NewSteamChat,
                LoginID = (uint)System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, int.MaxValue)
            });
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (AuthenticationException error)
        {
            AuthenticationRequired(error.Result switch
            {
                EResult.InvalidPassword => "Steam rejected these credentials. Check the account login name, which may differ from your profile name.",
                EResult.RateLimitExceeded => "Steam is limiting sign-in attempts. Wait before trying again.",
                _ => "Steam authentication returned " + error.Result + ". Start a new sign-in."
            });
        }
        catch (TimeoutException) { AuthenticationRequired("The sign-in timed out. Start a new sign-in."); }
        catch (Exception error) { AuthenticationRequired(error is ArgumentException ? error.Message : "Sign-in stopped: " + error.GetType().Name + ". Try again."); }
        finally { password = null; signingIn = false; }
    }
    private void AuthenticationRequired(string message)
    {
        needsAuth = true; password = null;
        lock (gate) { view.LoggedIn = false; view.QrSvg = null; view.AuthPrompt = null; }
        Change("auth_required", message); events.Add("warning", id, message); client.Disconnect();
    }
    private void LoggedOn(SteamUser.LoggedOnCallback callback)
    {
        if (callback.Result != EResult.OK)
        {
            if (callback.Result is EResult.InvalidPassword or EResult.AccessDenied or EResult.Expired)
            { vault.Forget(id); lock (gate) view.HasSavedSession = false; AuthenticationRequired("Your saved Steam session is no longer accepted. Sign in again."); }
            else { disconnectReason = callback.Result.ToString(); if (callback.Result == EResult.RateLimitExceeded) retryNotBefore = DateTimeOffset.UtcNow.AddMinutes(5); events.Add("warning", id, "Steam session returned " + callback.Result); client.Disconnect(); }
            return;
        }
        lock (gate)
        {
            view.LoggedIn = true; view.Connected = true; view.LastSteamResponse = DateTimeOffset.UtcNow;
            view.ConsecutiveProbeFailures = 0; onlineSince = DateTimeOffset.UtcNow;
            view.ConnectedSince = onlineSince; view.NextReconnectAt = null;
            view.SteamId = client.SteamID!.ConvertToUInt64().ToString(); view.PlayingElsewhere = false;
        }
        lastTick = DateTimeOffset.UtcNow; nextProbe = DateTimeOffset.UtcNow.AddMinutes(5);
        localAccounts[client.SteamID!.ConvertToUInt64()] = id;
        nextGroupSync = DateTimeOffset.MinValue;
        Change("online", "Signed in. Loading your owned games…"); events.Add("info", id, "Steam sign-in succeeded.");
        _ = RefreshLibraryAsync();
    }
    private void Disconnected(SteamClient.DisconnectedCallback callback)
    {
        friendsReady = false;
        clanMembershipReady = false;
        nextPendingClanSweep = DateTimeOffset.MinValue;
        lock (gate) pendingClans.Clear();
        regularGroups = [];
        groupRoomActivity = [];
        groupMessageTimes.Clear();
        lock (gate) { view.Connected = false; view.LoggedIn = false; view.PlayingAppIds = []; view.PlayingNames = []; }
        if (disposed || stop.IsCancellationRequested || needsAuth) return;
        if (vault.Get(id) is null) { AuthenticationRequired("Connection interrupted. Start a new sign-in."); return; }
        lock (gate) { view.Reconnects++; view.LastDisconnectAt = DateTimeOffset.UtcNow; view.LastDisconnectReason = disconnectReason; view.ConnectedSince = null; }
        if (onlineSince != default && DateTimeOffset.UtcNow - onlineSince >= TimeSpan.FromMinutes(10)) retryFailures = 0;
        onlineSince = default;
        int delay = ReconnectPolicy.DelaySeconds(++retryFailures) + Random.Shared.Next(0, 5);
        reconnectAt = DateTimeOffset.UtcNow.AddSeconds(delay);
        if (reconnectAt < retryNotBefore) reconnectAt = retryNotBefore;
        delay = Math.Max(1,(int)Math.Ceiling((reconnectAt-DateTimeOffset.UtcNow).TotalSeconds));
        lock (gate) view.NextReconnectAt = reconnectAt;
        disconnectReason = "transport_interrupted";
        Change("reconnecting", $"Connection lost. Retrying in {delay} seconds."); events.Add("warning", id, $"Steam disconnected; retry in {delay}s, failure streak {retryFailures}, initiated={callback.UserInitiated}.");
    }
    private void ApplyPresence(AccountSettings? config)
    {
        if (!accountInfoReady || !view.LoggedIn) return;
        var presence = (Status: config?.Presence ?? "online", Badge: config?.PresenceBadge ?? "normal");
        if (lastPresence == presence) return;
        client.Send(SteamAppearance.Packet(presence.Status, presence.Badge));
        lastPresence = presence;
        lock (gate) view.PersonaName = friends.GetPersonaName();
    }
    public async Task RefreshLibraryAsync()
    {
        if (!view.LoggedIn || !await networkCheck.WaitAsync(0, stop.Token)) return;
        try
        {
            var result = await player.GetOwnedGames(new CPlayer_GetOwnedGames_Request
            {
                steamid = client.SteamID!.ConvertToUInt64(), include_appinfo = true,
                include_free_sub = true, include_played_free_games = true, skip_unvetted_apps = false
            });
            if (result.Result != EResult.OK) throw new InvalidOperationException(result.Result.ToString());
            var verifiedMissing = new List<uint>();
            var returnedIds = result.Body.games.Select(g => (uint)g.appid).ToHashSet();
            foreach (var appId in (store.Account(id)?.SelectedAppIds ?? []).Take(GameSelection.SteamLimit).Where(appId => !returnedIds.Contains(appId)))
            {
                try
                {
                    async Task<SteamApps.AppOwnershipTicketCallback> Ownership() => await apps.GetAppOwnershipTicket(appId);
                    var ownership = await Ownership().WaitAsync(TimeSpan.FromSeconds(8), stop.Token);
                    if (ownership.Result == EResult.OK && ownership.Ticket.Length > 0) verifiedMissing.Add(appId);
                    else events.Add("warning", id, $"Selected App {appId} was absent from the library and ownership could not be verified.");
                }
                catch (Exception error) when (error is TimeoutException or AsyncJobFailedException) { events.Add("warning", id, $"Ownership check for App {appId} did not complete. It remains inactive."); }
            }
            lock (gate)
            {
                var library = new Dictionary<uint, LibraryGame>();
                foreach (var game in result.Body.games.Where(x => x.appid > 0))
                {
                    var appId = (uint)game.appid;
                    var record = statistics.Games.GetValueOrDefault(appId) ?? new LibraryGame { AppId = appId };
                    record.Name = game.name ?? $"App {appId}"; record.SteamMinutes = (uint)Math.Max(0, game.playtime_forever); record.SteamHoursReported = true;
                    record.EstimatedTotalSeconds = Math.Max(record.EstimatedTotalSeconds, record.SteamMinutes * 60d); library[appId] = record;
                }
                foreach (var appId in verifiedMissing)
                {
                    var record = statistics.Games.GetValueOrDefault(appId) ?? new LibraryGame { AppId = appId, Name = appId == 570 ? "Dota 2" : $"App {appId}" };
                    record.SteamHoursReported = false;
                    library[appId] = record;
                }
                statistics.Games = library; statistics.LastLibrarySync = DateTimeOffset.UtcNow; view.LastSteamResponse = DateTimeOffset.UtcNow;
                view.LibraryCount = library.Count;
                store.Write($"statistics-{id}.json", statistics);
            }
            events.Add("info", id, $"Loaded {statistics.Games.Count} owned games.");
            nextReassert = DateTimeOffset.MinValue;
        }
        catch (Exception error) when (!stop.IsCancellationRequested) { events.Add("warning", id, "Library refresh failed: " + error.GetType().Name + ". Cached games remain available."); }
        finally { networkCheck.Release(); }
    }
    public async Task TickAsync(DateTimeOffset now)
    {
        if (disposed) return;
        var config = store.Account(id); if (config is null) return;
        if (!client.IsConnected && !needsAuth && now >= reconnectAt) Connect();
        var directInvitesEnabled = config.Enabled && GroupAutoJoin.Allows(config.AutoJoinGroups, JoinSource.Direct);
        if (!directInvitesEnabled) nextPendingClanSweep = DateTimeOffset.MinValue;
        else if (friendsReady && client.SteamID is not null && now >= nextPendingClanSweep)
        {
            nextPendingClanSweep = now.AddMinutes(10);
            QueuePendingClanInvites();
        }
        if (client.SteamID is not null && now >= nextGroupSync)
        { nextGroupSync = now.AddSeconds(30); _ = SyncGroupChatsAsync(); }
        var elapsed = Math.Clamp((now - lastTick).TotalSeconds, 0, 10); lastTick = now;
        lock (gate)
        {
            if (view.LoggedIn && view.PlayingAppIds.Count > 0 && !view.PlayingElsewhere)
            {
                statistics.SessionSeconds += elapsed;
                var date = now.UtcDateTime.ToString("yyyy-MM-dd");
                if (!statistics.DailySeconds.TryGetValue(date, out var day)) statistics.DailySeconds[date] = day = [];
                foreach (var appId in view.PlayingAppIds)
                    if (statistics.Games.TryGetValue(appId, out var game))
                    { game.IdleSeconds += elapsed; game.EstimatedTotalSeconds += elapsed; day[appId] = day.GetValueOrDefault(appId) + elapsed; }
            }
        }
        if (!view.LoggedIn) return;
        if (config.Enabled && client.SteamID is { } steamId && now >= nextProfileCommentCheck)
        {
            nextProfileCommentCheck = now.AddSeconds(30);
            _ = CheckProfileCommentsAsync(steamId.ConvertToUInt64(), config.AiReplies.DailyLimit);
        }
        AcceptIncomingFriendRequests(config, now);
        ApplyPresence(config);
        var allowed = config.Enabled && !config.Paused && ScheduleRule.Allows(config.Schedule, now) && !view.PlayingElsewhere;
        lock (gate)
        {
            var rotate = config.SelectionMode == "rotate" && now - lastRotation >= TimeSpan.FromMinutes(config.RotationMinutes);
            chosen = GameSelection.Choose(config, statistics.Games, chosen, rotate);
            if (rotate) lastRotation = now;
        }
        ProfileDisplayPlan plan;
        lock (gate) plan = ProfileDisplayRule.Choose(config, statistics.Games, chosen, now, allowed);
        var playing = plan.SteamGames;
        lock (gate) { view.RequestedProfileDisplay = plan.Label; view.NextProfileDisplayChange = plan.NextChange; }
        var state = !config.Enabled || config.Paused ? "paused" : !ScheduleRule.Allows(config.Schedule, now) ? "scheduled" : view.PlayingElsewhere ? "playing_elsewhere" : playing.Count == 0 && plan.CustomText is null ? "idle" : "idling";
        Change(state, state switch
        {
            "paused" => "Paused by you.", "scheduled" => "Outside the configured schedule.",
            "playing_elsewhere" => "Paused while this account is playing elsewhere.",
            "idle" => "Choose owned games, or review exclusions and hour targets.",
            _ => $"Reporting {playing.Count} game(s) as playing."
        });
        if (!playing.SequenceEqual(view.PlayingAppIds) || plan.CustomText != lastCustomDisplay || now >= nextReassert)
        {
            if (!view.PlayingElsewhere)
            {
                // A clean transition helps Steam refresh non-Steam custom names.
                if (plan.CustomText is not null && plan.CustomText != lastCustomDisplay)
                {
                    client.Send(ProfileDisplayRule.Packet(new([], null, null, null)));
                    await Task.Delay(250, stop.Token);
                    if (!client.IsConnected || store.Account(id) is not { Enabled: true, Paused: false } || view.PlayingElsewhere) return;
                }
                client.Send(ProfileDisplayRule.Packet(plan));
            }
            lastCustomDisplay = plan.CustomText;
            lock (gate) { view.PlayingAppIds = [.. playing]; view.PlayingNames = playing.Select(x => statistics.Games.GetValueOrDefault(x)?.Name ?? $"App {x}").ToList(); }
            nextReassert = now.AddMinutes(15);
            nextPresence = now.AddSeconds(5);
        }
        if (now >= nextProbe) { nextProbe = now.AddMinutes(5); _ = ProbeAsync(); }
        if (now >= nextPresence) { nextPresence = now.AddMinutes(5); _ = CheckReportedPresenceAsync(); }
        if (now >= nextSave)
        {
            nextSave = now.AddMinutes(1);
            lock (gate)
            {
                foreach (var date in statistics.DailySeconds.Keys.OrderDescending().Skip(90).ToList()) statistics.DailySeconds.Remove(date);
                store.Write($"statistics-{id}.json", statistics);
            }
        }
        await Task.CompletedTask;
    }
    public object ReadProfileComments()
    {
        var snapshot = Snapshot();
        return profileComments.Read(ProfileCommentOwner(), DateTimeOffset.UtcNow,
            snapshot.Connected && snapshot.LoggedIn ? profileCommentStatus : "Waiting for Steam");
    }

    private string ProfileCommentOwner() => Snapshot().SteamId
        ?? throw new ArgumentException("Connect this Steam account to use the profile comment inbox.");

    public void ConfigureProfileComments(bool enabled) =>
        profileComments.Configure(ProfileCommentOwner(), enabled, DateTimeOffset.UtcNow);

    public void DismissProfileComment(string id) => profileComments.Dismiss(ProfileCommentOwner(), id);

    private async Task CheckProfileCommentsAsync(ulong steamId, int dailyLimit)
    {
        if (!await profileCommentPoll.WaitAsync(0)) return;
        try
        {
            var owner = steamId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!profileComments.Enabled(owner)) return;
            var token = stop.Token;
            var request = new CCommunity_GetCommentThread_Request
            {
                steamid = steamId,
                comment_thread_type = (int)SteamKit2.Internal.ECommentThreadType.k_ECommentThreadTypeProfile,
                count = 50,
                oldest_first = false
            };
            async Task<SteamUnifiedMessages.ServiceMethodResponse<CCommunity_GetCommentThread_Response>> Read()
                => await community.GetCommentThread(request);
            var result = await Read().WaitAsync(TimeSpan.FromSeconds(12), token);
            if (result.Result != EResult.OK)
            {
                profileCommentStatus = $"Steam returned {result.Result}";
                return;
            }
            var comments = result.Body.comments
                .Where(row => row.gidcomment != 0 && row.steamid != 0 && row.steamid != steamId
                    && new SteamID(row.steamid).AccountType == EAccountType.Individual
                    && !row.hidden && !row.hidden_by_user && !row.deleted && !string.IsNullOrWhiteSpace(row.text))
                .Select(row => new ProfileCommentInput(row.gidcomment.ToString(), row.steamid.ToString(),
                    DateTimeOffset.FromUnixTimeSeconds(row.timestamp), row.text));
            await profileComments.ObserveAsync(owner, comments, DateTimeOffset.UtcNow,
                (text, cancellation) => AiReplyService.For(store).ScreenCommentAsync(id, dailyLimit, text, cancellation), token);
            profileCommentStatus = "Steam profile checked";
        }
        catch (OperationCanceledException) { }
        catch (Exception) { profileCommentStatus = "Profile comment check failed. HourBoostr will try again."; }
        finally { profileCommentPoll.Release(); }
    }
    private void AcceptIncomingFriendRequests(AccountSettings config, DateTimeOffset now)
    {
        if (!config.Enabled || !config.AutoAcceptFriendRequests || client.SteamID is null) return;
        lock (gate)
        {
            foreach (var value in pendingFriends.ToArray())
            {
                var requester = new SteamID(value);
                var relationship = friends.GetFriendRelationship(requester);
                if (relationship != EFriendRelationship.RequestRecipient) { pendingFriends.Remove(value); continue; }
                if (!friendRequestGate.TryReserve(true, value, client.SteamID.ConvertToUInt64(), requester.AccountType, relationship, now)) continue;
                acceptingFriends.Add(value);
                try { friends.AddFriend(requester); }
                catch (Exception error) { acceptingFriends.Remove(value); events.Add("warning", id, "Friend request acceptance failed: " + error.GetType().Name); }
                break;
            }
        }
    }
    private void MarkSteamActivity()
    {
        lock (gate) { if (view.LoggedIn) { view.LastSteamResponse = DateTimeOffset.UtcNow; view.ConsecutiveProbeFailures = 0; } }
    }
    private async Task ProbeAsync()
    {
        if (!await healthCheck.WaitAsync(0, stop.Token)) return;
        try
        {
            var request = new CPlayer_GetOwnedGames_Request { steamid = client.SteamID!.ConvertToUInt64(), include_appinfo = false, include_played_free_games = true };
            lock (gate) { if (statistics.Games.Count > 0) request.appids_filter.Add(statistics.Games.Keys.First()); }
            async Task<SteamUnifiedMessages.ServiceMethodResponse<CPlayer_GetOwnedGames_Response>> Query() => await player.GetOwnedGames(request);
            var result = await Query().WaitAsync(TimeSpan.FromSeconds(20), stop.Token);
            if (result.Result == EResult.OK) MarkSteamActivity();
            else { lock (gate) view.ConsecutiveProbeFailures++; events.Add("warning", id, "Steam health check returned " + result.Result); }
        }
        catch (Exception error) when (!stop.IsCancellationRequested) { lock (gate) view.ConsecutiveProbeFailures++; events.Add("warning", id, "Steam health check failed: " + error.GetType().Name); }
        finally { healthCheck.Release(); }
    }
    private async Task CheckReportedPresenceAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var xml = await http.GetStringAsync($"https://steamcommunity.com/profiles/{client.SteamID!.ConvertToUInt64()}/?xml=1", stop.Token);
            var document = XDocument.Parse(xml);
            var state = document.Root?.Element("stateMessage")?.Value;
            lock (gate) { view.ReportedPresence = state is null ? "Not available for this profile" : System.Net.WebUtility.HtmlDecode(state.Replace("<br/>", " · ").Replace("<br>", " · ")); view.PresenceCheckedAt = DateTimeOffset.UtcNow; }
        }
        catch (Exception) when (!stop.IsCancellationRequested) { lock (gate) { view.ReportedPresence = "Profile presence could not be checked"; view.PresenceCheckedAt = DateTimeOffset.UtcNow; } }
    }
    private async Task SyncGroupChatsAsync()
    {
        if (!await groupSync.WaitAsync(0)) return;
        try
        {
            var config = store.Account(id);
            var state = Snapshot();
            var owner = state.SteamId;
            if (owner is null || !client.IsConnected) return;
            var selected = config is { Enabled: true } ? groupRegulars.SelectedGroups(owner, DateTimeOffset.UtcNow) : [];
            var replyEnabled = config is { Enabled: true, GroupReplies.Enabled: true };
            var joinFromGroup = config is { Enabled: true } && GroupAutoJoin.Allows(config.AutoJoinGroups, JoinSource.GroupChat);
            var enabled = replyEnabled || joinFromGroup || selected.Length > 0;
            var checkPosting = config is { Enabled: true, GroupReplies.CheckPostingOnJoin: true } && state.ConnectedSince.HasValue;
            var seedMembership = state.ConnectedSince.HasValue && chatMembershipSession != state.ConnectedSince;
            if (!enabled && !groupsActive && !checkPosting && !seedMembership) return;
            var request = new CChatRoom_SetSessionActiveChatRoomGroups_Request();
            if (enabled || checkPosting || seedMembership)
            {
                GroupPostingCheck[] postingChecks = [];
                var joined = await GetRegularGroupsAsync(stop.Token, checkPosting ? groups =>
                    postingChecks = GroupAutoLeave.NewAutoJoins(groups, DateTimeOffset.UtcNow,
                        (group, joinedAt) => groupMembership.HasAutomaticChatJoin(owner, group, joinedAt)).ToArray() : null, owner);
                chatMembershipSession = state.ConnectedSince;
                if (enabled)
                    request.chat_group_ids.AddRange(joined.Where(group => replyEnabled || joinFromGroup || selected.Contains(group.Id))
                        .Select(group => ulong.Parse(group.Id, System.Globalization.CultureInfo.InvariantCulture)));
                if (postingChecks.Length > 0)
                    _ = CheckNewGroupPostingAsync(state, postingChecks, stop.Token);
            }
            if (!enabled && !groupsActive) return;
            var active = await groupChat.SetSessionActiveChatRoomGroups(request).ToTask().WaitAsync(TimeSpan.FromSeconds(12), stop.Token);
            if (active.Result != EResult.OK) throw new InvalidOperationException();
            groupsActive = enabled; MarkSteamActivity();
            if (lastGroupCount != request.chat_group_ids.Count)
            {
                lastGroupCount = request.chat_group_ids.Count;
                events.Add("info", id, $"Subscribed to {lastGroupCount} joined Steam chat group(s).");
            }
            if (replyEnabled) await RecoverGroupMessagesAsync();
        }
        catch (Exception)
        {
            if (!stop.IsCancellationRequested) events.Add("warning", id, "Steam group sync could not be completed. HourBoostr will retry.");
        }
        finally { groupSync.Release(); }
    }
    private async Task CheckNewGroupPostingAsync(AccountView state, GroupPostingCheck[] checks, CancellationToken token)
    {
        if (groupLeaveBatch.Running || !await groupDeparture.WaitAsync(0)) return;
        try
        {
            bool CanCheck()
            {
                if (token.IsCancellationRequested || groupLeaveBatch.Running || !IsGroupOwnerConnected(state.SteamId!)) return false;
                lock (gate) if (view.ConnectedSince != state.ConnectedSince) return false;
                return store.Account(id) is { Enabled: true, GroupReplies.CheckPostingOnJoin: true };
            }

            if (!CanCheck() || DateTimeOffset.UtcNow < nextPostingCheck) return;
            var owner = state.SteamId!;
            var check = checks.FirstOrDefault(item => groupMembership.ClaimPostingCheck(owner, item.Group, item.JoinedAt));
            if (check is null) return;
            nextPostingCheck = DateTimeOffset.UtcNow.AddSeconds(20);
            var result = await GroupAutoLeave.CheckAsync(check, async (room, message, cancellation) =>
            {
                var response = await groupChat.SendChatMessage(new CChatRoom_SendChatMessage_Request
                {
                    chat_group_id = check.Group, chat_id = room, message = message, echo_to_sender = false
                }).ToTask().WaitAsync(TimeSpan.FromSeconds(5), cancellation);
                return response.Result;
            }, CanCheck, token);

            if (result == GroupPostingResult.Denied && CanCheck())
            {
                var latest = await GetChatGroupPairsAsync(owner, token);
                if (CanCheck() && GroupAutoLeave.IsSameJoin(check, latest) &&
                    await LeaveSteamChatAsync(owner, check.Group, token) == EResult.OK)
                {
                    events.Add("info", id, $"Automatically left Steam chat group {check.Group} after Steam denied posting.");
                    nextGroupSync = DateTimeOffset.MinValue;
                    return;
                }
            }

            if (!token.IsCancellationRequested)
                events.Add("info", id, result == GroupPostingResult.Sent
                    ? $"Steam accepted the greeting in new chat group {check.Group}. Membership kept."
                    : $"No group departure was confirmed for chat group {check.Group}.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!token.IsCancellationRequested) events.Add("warning", id, "The new group posting check could not be completed.");
        }
        finally { groupDeparture.Release(); }
    }

    private async Task<EResult> LeaveSteamChatAsync(string owner, ulong group, CancellationToken token)
    {
        var result = await groupChat.LeaveChatRoomGroup(new CChatRoom_LeaveChatRoomGroup_Request { chat_group_id = group })
            .ToTask().WaitAsync(TimeSpan.FromSeconds(8), token);
        if (result.Result != EResult.OK) return result.Result;
        MarkSteamActivity();
        groupMembership.ObserveChatChange(owner, new(ChatId: group), EChatRoomMemberStateChange.k_EChatRoomMemberStateChange_Parted);
        groupRoomActivity = groupRoomActivity.Where(room => room.Group != group).ToArray();
        regularGroups = regularGroups.Where(joined => joined.Id != group.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        return EResult.OK;
    }

    internal GroupLeaveProgress? GroupLeaveProgress => groupLeaveBatch.Current;

    private AccountView RequireGroupAccount()
    {
        var state = Snapshot();
        if (state.SteamId is null || state.ConnectedSince is null || !IsGroupOwnerConnected(state.SteamId))
            throw new ArgumentException("Sign in to this Steam account to manage its groups.");
        if (!clanMembershipReady) throw new ArgumentException("Steam group memberships are still loading. Try Refresh.");
        return state;
    }

    internal async Task<ManagedSteamGroup[]> ReadManagedGroupsAsync(CancellationToken token)
    {
        try { return await ReadManagedGroupsAsync(RequireGroupAccount(), token); }
        catch (GroupJoinException error) { throw new ArgumentException(error.Message); }
        catch (Exception error) when (error is HttpRequestException or TimeoutException)
        { throw new ArgumentException("Steam did not return the joined groups. Try Refresh."); }
    }

    private async Task<ManagedSteamGroup[]> ReadManagedGroupsAsync(AccountView state, CancellationToken token)
    {
        var pairs = await GetChatGroupPairsAsync(state.SteamId, token);
        RequireSameGroupConnection(state);
        var groups = pairs.Where(group => group.user_chat_group_state is { time_joined: > 0 } &&
            group.group_summary is { chat_group_id: > 0 })
            .Select(group => new ManagedSteamGroup("chat", group.group_summary.chat_group_id.ToString(),
                group.group_summary.chat_group_name ?? "Steam group chat")).ToList();
        var clanCount = friends.GetClanCount();
        for (var index = 0; index < clanCount; index++)
        {
            var clan = friends.GetClanByIndex(index);
            if (clan is null || !GroupInvitation.IsClan(clan.ConvertToUInt64()) || friends.GetClanRelationship(clan) != EClanRelationship.Member)
                continue;
            var name = friends.GetClanName(clan);
            groups.Add(new("community", clan.ConvertToUInt64().ToString(), string.IsNullOrWhiteSpace(name) ? "Steam Community group" : name));
        }
        return groups.DistinctBy(group => (group.Kind, group.Id))
            .OrderBy(group => group.Name, StringComparer.OrdinalIgnoreCase).ThenBy(group => group.Id, StringComparer.Ordinal).ToArray();
    }

    internal GroupLeaveProgress StartGroupLeave(GroupLeaveRequest request)
    {
        var state = RequireGroupAccount();
        return groupLeaveBatch.Start(request, (targets, record) => RunGroupLeaveAsync(state, targets, record));
    }

    private void RequireSameGroupConnection(AccountView state)
    {
        if (!IsGroupOwnerConnected(state.SteamId!) || !clanMembershipReady || Snapshot().ConnectedSince != state.ConnectedSince)
            throw new GroupJoinException("Steam reconnected during the group request. Refresh before retrying.");
    }

    private async Task RunGroupLeaveAsync(AccountView state, GroupLeaveTarget[] targets, Action<GroupLeaveResult> record)
    {
        await groupDeparture.WaitAsync(stop.Token);
        try
        {
            RequireSameGroupConnection(state);
            var joined = (await ReadManagedGroupsAsync(state, stop.Token)).ToDictionary(group => new GroupLeaveTarget(group.Kind, group.Id));
            var selected = new List<ManagedSteamGroup>();
            foreach (var target in targets)
            {
                if (joined.TryGetValue(target, out var group)) selected.Add(group);
                else record(new(target.Kind, target.Id, "", "not_joined"));
            }

            foreach (var group in selected.Where(group => group.Kind == "chat"))
            {
                RequireSameGroupConnection(state);
                var outcome = await LeaveSteamChatAsync(state.SteamId!, ulong.Parse(group.Id), stop.Token);
                if (outcome is EResult.RateLimitExceeded or EResult.LimitExceeded)
                    throw new GroupJoinException("Steam is rate limiting group requests. Refresh before trying the remaining groups.");
                record(new(group.Kind, group.Id, group.Name, outcome == EResult.OK ? "left" : "failed"));
                await Task.Delay(350, stop.Token);
            }
            foreach (var chunk in selected.Where(group => group.Kind == "community").Chunk(20))
            {
                RequireSameGroupConnection(state);
                var confirmed = await groupTransport.LeaveCommunityGroups(state.SteamId!, chunk.Select(group => ulong.Parse(group.Id)).ToArray(), stop.Token);
                groupMembership.ObserveClans(state.SteamId!, confirmed.ToDictionary(clan => clan, _ => false), incremental: true);
                foreach (var group in chunk)
                    record(new(group.Kind, group.Id, group.Name, confirmed.Contains(ulong.Parse(group.Id)) ? "left" : "unconfirmed"));
                await Task.Delay(500, stop.Token);
            }
        }
        finally
        {
            nextGroupSync = DateTimeOffset.MinValue;
            groupDeparture.Release();
        }
    }

    private async Task<IReadOnlyList<CChatRoomSummaryPair>> GetChatGroupPairsAsync(string? owner, CancellationToken token)
    {
        var revision = owner is null ? 0 : groupMembership.ChatRevision;
        async Task<SteamUnifiedMessages.ServiceMethodResponse<CChatRoom_GetMyChatRoomGroups_Response>> Query()
            => await groupChat.GetMyChatRoomGroups(new CChatRoom_GetMyChatRoomGroups_Request());
        var result = await Query().WaitAsync(TimeSpan.FromSeconds(12), token);
        if (result.Result != EResult.OK) throw new HttpRequestException("Steam did not return the joined groups.");
        if (owner is not null)
        {
            if (!client.IsConnected || client.SteamID?.ConvertToUInt64().ToString() != owner)
                throw new HttpRequestException("Steam connection changed while reading joined groups.");
            groupMembership.ObserveChats(owner, result.Body.chat_room_groups, revision);
        }
        return result.Body.chat_room_groups;
    }

    private async Task<RegularGroup[]> GetRegularGroupsAsync(CancellationToken token,
        Action<IEnumerable<CChatRoomSummaryPair>>? inspect = null, string? owner = null)
    {
        var groups = await GetChatGroupPairsAsync(owner, token);
        inspect?.Invoke(groups);
        var joined = groups.Where(group => group.user_chat_group_state is { time_joined: > 0 } &&
            group.group_summary is { chat_group_id: > 0 }).ToArray();
        groupRoomActivity = joined
            .SelectMany(group => group.group_summary.chat_rooms.Select(room =>
                (group.group_summary.chat_group_id, room.chat_id, room.time_last_message))).ToArray();
        return regularGroups = joined
            .Select(group => new RegularGroup(group.group_summary.chat_group_id.ToString(), group.group_summary.chat_group_name ?? "Steam group"))
            .DistinctBy(group => group.Id).OrderBy(group => group.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private async Task RecoverGroupMessagesAsync()
    {
        var owner = client.SteamID;
        if (owner is null) return;
        var oldest = Math.Max(onlineSince.ToUnixTimeSeconds(), DateTimeOffset.UtcNow.AddSeconds(-45).ToUnixTimeSeconds());
        var rooms = groupRoomActivity.Where(room => room.Updated >= oldest &&
            room.Updated > groupMessageTimes.GetValueOrDefault((room.Group, room.Room)))
            .OrderByDescending(room => room.Updated).Take(4);
        foreach (var room in rooms)
        {
            var history = await groupChat.GetMessageHistory(new CChatRoom_GetMessageHistory_Request
            {
                chat_group_id = room.Group, chat_id = room.Room, max_count = 3
            }).ToTask().WaitAsync(TimeSpan.FromSeconds(4), stop.Token);
            if (history.Result != EResult.OK || !client.IsConnected || client.SteamID?.ConvertToUInt64() != owner.ConvertToUInt64())
                continue;
            var latest = history.Body.messages.OrderByDescending(message => message.server_timestamp)
                .ThenByDescending(message => message.ordinal).FirstOrDefault();
            if (latest is null || latest.server_timestamp < room.Updated) continue;
            var key = (room.Group, room.Room);
            var previous = groupMessageTimes.GetValueOrDefault(key);
            if (latest.server_timestamp <= previous) continue;
            NoteGroupMessageTime(key, latest.server_timestamp);
            if (latest.deleted || latest.server_message is not null || latest.sender == 0 || latest.sender == owner.AccountID ||
                string.IsNullOrWhiteSpace(latest.message)) continue;
            var sender = new SteamID(latest.sender, owner.AccountUniverse, EAccountType.Individual);
            _ = DispatchGroupReplyAsync(new CChatRoom_IncomingChatMessage_Notification
            {
                chat_group_id = room.Group, chat_id = room.Room, ordinal = latest.ordinal,
                timestamp = latest.server_timestamp, steamid_sender = sender.ConvertToUInt64(), message = latest.message
            });
        }
    }

    private void NoteGroupMessageTime((ulong Group, ulong Room) room, uint timestamp)
    {
        if (groupMessageTimes.Count < 4096 || groupMessageTimes.ContainsKey(room))
            groupMessageTimes.AddOrUpdate(room, timestamp, (_, seen) => Math.Max(seen, timestamp));
    }

    private string RegularsOwner()
    {
        var snapshot = Snapshot();
        if (!snapshot.LoggedIn || !client.IsConnected || snapshot.SteamId is null || store.Account(id) is not { Enabled: true })
            throw new ArgumentException("Connect this Steam account to use Group Regulars.");
        return snapshot.SteamId;
    }

    private bool CanSuggestFriend(ulong steamId)
    {
        var target = new SteamID(steamId);
        return friendsReady && target.IsValid && target.AccountType == EAccountType.Individual
            && !localAccounts.ContainsKey(steamId) && friends.GetFriendRelationship(target) == EFriendRelationship.None;
    }

    public async Task<object> ReadRegularsAsync(CancellationToken token)
    {
        var owner = RegularsOwner();
        var groups = await GetRegularGroupsAsync(token);
        if (RegularsOwner() != owner) throw new ArgumentException("The Steam account changed. Refresh Group Regulars.");
        var joined = groups.Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
        var suggestions = groupRegulars.Suggestions(owner, joined, DateTimeOffset.UtcNow)
            .Where(person => CanSuggestFriend(ulong.Parse(person.SteamId))).Take(15);
        return new { groups, groupIds = groupRegulars.SelectedGroups(owner), suggestions = suggestions.ToArray(), consentCommand = $"!addme {owner}" };
    }

    public void ConfigureRegulars(RegularSettings request)
    {
        var owner = RegularsOwner();
        if (request.GroupIds is null || request.GroupIds.Length > 5 || request.GroupIds.Distinct().Count() != request.GroupIds.Length
            || request.GroupIds.Any(id => !regularGroups.Any(group => group.Id == id)))
            throw new ArgumentException("Choose up to five joined groups from the list.");
        groupRegulars.SaveGroups(owner, request.GroupIds);
        nextGroupSync = DateTimeOffset.MinValue;
    }

    public void ActOnRegular(RegularAction action)
    {
        var owner = RegularsOwner();
        if (action.Action is not ("add" or "dismiss") || !ulong.TryParse(action.SteamId, out var sender) || !CanSuggestFriend(sender))
            throw new ArgumentException("This person is no longer eligible for a friend request.");
        var joined = regularGroups.Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
        groupRegulars.Act(owner, sender, joined, DateTimeOffset.UtcNow, action.Action == "add", () =>
        {
            if (RegularsOwner() != owner || !CanSuggestFriend(sender))
                throw new ArgumentException("The Steam connection or relationship changed.");
            friends.AddFriend(new SteamID(sender));
        });
    }

    private Task DispatchGroupReplyAsync(CChatRoom_IncomingChatMessage_Notification incoming)
    {
        NoteGroupMessageTime((incoming.chat_group_id, incoming.chat_id), incoming.timestamp);
        if (incoming.server_message is null && !string.IsNullOrWhiteSpace(incoming.message) &&
            incoming.steamid_sender != client.SteamID?.ConvertToUInt64() && !IsAutomatedGroupSender(incoming.steamid_sender) &&
            store.Account(id) is { Enabled: true, AiReplies.Groups: true } config &&
            config.GroupReplies.AllowsGroup(incoming.chat_group_id))
            return groupReplyQueue.OfferAsync(incoming, ReplyToGroupAsync);
        return ReplyToGroupAsync(incoming);
    }

    private async Task ReplyToGroupAsync(CChatRoom_IncomingChatMessage_Notification incoming)
    {
        MarkSteamActivity();
        try
        {
            var config = store.Account(id);
            if (config?.GroupReplies.Enabled == true && DateTimeOffset.UtcNow >= nextGroupDiagnostic)
            {
                nextGroupDiagnostic = DateTimeOffset.UtcNow.AddSeconds(10);
                events.Add("info", id, $"Group notification received: system={incoming.server_message is not null}, text={!string.IsNullOrWhiteSpace(incoming.message)}, automatedSender={IsAutomatedGroupSender(incoming.steamid_sender)}, ageSeconds={DateTimeOffset.UtcNow.ToUnixTimeSeconds() - incoming.timestamp}.");
            }
            if (stop.IsCancellationRequested || config is not { Enabled: true } || client.SteamID is null || incoming.server_message is not null || string.IsNullOrWhiteSpace(incoming.message) || IsAutomatedGroupSender(incoming.steamid_sender)) return;
            var now = DateTimeOffset.UtcNow;
            var replySession = onlineSince;
            var owner = client.SteamID.ConvertToUInt64();
            if (incoming.timestamp == 0 || Math.Abs(now.ToUnixTimeSeconds() - incoming.timestamp) > 60) return;
            if (incoming.timestamp >= now.ToUnixTimeSeconds() - 120
                && autoJoin.Observe(client.SteamID.ConvertToUInt64().ToString(), JoinSource.GroupChat,
                    $"{incoming.chat_group_id}:{incoming.chat_id}", incoming.message, config.AutoJoinGroups)) return;
            if (CanSuggestFriend(incoming.steamid_sender))
            {
                try
                {
                    var groupId = incoming.chat_group_id.ToString();
                    if (regularGroups.Any(group => group.Id == groupId)
                        && groupRegulars.Observe(client.SteamID.ConvertToUInt64().ToString(), incoming.steamid_sender,
                            friends.GetFriendPersonaName(new SteamID(incoming.steamid_sender)) ?? "", groupId, incoming.message,
                            DateTimeOffset.FromUnixTimeSeconds(incoming.timestamp), DateTimeOffset.UtcNow))
                        return;
                }
                catch (IOException)
                {
                    // A storage issue in the private suggestions feature must not stop existing chat replies.
                }
            }
            var room = $"{incoming.chat_group_id}:{incoming.chat_id}";
            if (!config.GroupReplies.AllowsGroup(incoming.chat_group_id)) return;
            var useAi = config.AiReplies.Groups;
            if (useAi)
            {
                var remaining = groupReplyGate.Remaining(config.GroupReplies, incoming.chat_group_id, incoming.chat_id, DateTimeOffset.UtcNow);
                if (remaining >= TimeSpan.FromMinutes(1)) return;
                if (remaining > TimeSpan.Zero)
                    await Task.Delay((int)Math.Ceiling(remaining.TotalMilliseconds), stop.Token);
                if (!client.IsConnected || client.SteamID?.ConvertToUInt64() != owner || onlineSince != replySession ||
                    store.Account(id) is not { Enabled: true, GroupReplies.Enabled: true, AiReplies.Groups: true } current)
                    return;
                config = current;
            }
            var reply = groupReplyGate.Reserve(config.GroupReplies, incoming.chat_group_id, incoming.chat_id, incoming.steamid_sender,
                client.SteamID.ConvertToUInt64(), incoming.timestamp, incoming.ordinal, DateTimeOffset.UtcNow, useAi);
            if (reply is null) return;
            var replySource = useAi ? "AI" : "preset";
            if (useAi)
            {
                reply = await AiReplyService.For(store).GenerateAsync(id, config.AiReplies, $"group:{incoming.chat_group_id}:{incoming.chat_id}",
                    incoming.message, stop.Token, groupSender: incoming.steamid_sender, waitForCapacity: true, preset: reason =>
                    {
                        if (!groupPresetGuard.Claim(room, DateTimeOffset.UtcNow)) return null;
                        replySource = $"preset, {reason}";
                        return groupReplyGate.NextPreset(config.GroupReplies, incoming.chat_group_id, incoming.chat_id);
                    });
                if (string.IsNullOrWhiteSpace(reply)) return;
            }
            await AutomaticReplyDelay.SendAsync(
                () => client.IsConnected && client.SteamID?.ConvertToUInt64() == owner && onlineSince == replySession &&
                    !groupLeaveBatch.Running && store.Account(id) is { Enabled: true } current &&
                    current.GroupReplies.AllowsGroup(incoming.chat_group_id) && current.AiReplies.Groups == useAi,
                async () =>
                {
                    var sender = new SteamID(incoming.steamid_sender);
                    var addressed = MentionGroupSender(sender.AccountID, friends.GetFriendPersonaName(sender), reply);
                    var result = await groupChat.SendChatMessage(new CChatRoom_SendChatMessage_Request {
                        chat_group_id = incoming.chat_group_id, chat_id = incoming.chat_id, message = addressed, echo_to_sender = false })
                        .ToTask().WaitAsync(TimeSpan.FromSeconds(15), stop.Token);
                    var outcome = result.Result;
                    if (outcome == EResult.OK && replySource == "AI") groupPresetGuard.ConfirmAi(room, now);
                    events.Add(outcome == EResult.OK ? "info" : "warning", id, outcome == EResult.OK
                        ? $"Sent an automatic group reply ({replySource})."
                        : $"Steam returned {outcome} ({(int)outcome}) for an automatic group reply ({replySource}). No retry scheduled.");
                }, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!stop.IsCancellationRequested)
                events.Add("warning", id, $"Group reply could not be delivered ({error.GetType().Name}). No retry scheduled.");
        }
    }
    internal static string MentionGroupSender(uint accountId, string? personaName, string reply)
    {
        var label = new string((personaName ?? "").Where(c => !char.IsControl(c) && c is not ('[' or ']' or '\\')).ToArray()).Trim();
        if (label.Length == 0 || label == "[unknown]" || label == "unknown") label = "member";
        return FormattableString.Invariant($"[mention={accountId}]@{label}[/mention] {reply}");
    }

    private bool IsAutomatedGroupSender(ulong sender) => localAccounts.TryGetValue(sender, out var senderAccount)
        && store.Account(senderAccount) is { Enabled: true, GroupReplies.Enabled: true };
    private async Task SendFriendWelcomeAsync(ulong recipient)
    {
        try
        {
            var config = store.Account(id);
            if (stop.IsCancellationRequested || config is null || !friendWelcomeGate.TryClaim(recipient, true, config)) return;
            await AutomaticReplyDelay.SendAsync(
                () => client.IsConnected && store.Account(id) is { Enabled: true, AutoAcceptFriendRequests: true, FriendWelcomeEnabled: true },
                async () =>
                {
                    var result = await messages.SendMessage(new CFriendMessages_SendMessage_Request { steamid = recipient, chat_entry_type = (int)EChatEntryType.ChatMsg, message = config.FriendWelcomeMessage, contains_bbcode = false, echo_to_sender = false });
                    events.Add(result.Result == EResult.OK ? "info" : "warning", id, result.Result == EResult.OK ? "Sent the configured friend welcome message." : "Friend welcome delivery was not confirmed by Steam; no automatic retry will be made.");
                }, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception) { if (!stop.IsCancellationRequested) events.Add("warning", id, "Friend welcome could not be delivered; no automatic retry will be made."); }
    }
    private async Task ReplyAsync(ulong sender, int entryType, bool localEcho, string text, string? plain = null, bool unified = false)
    {
        MarkSteamActivity();
        if (entryType != (int)EChatEntryType.ChatMsg || localEcho || stop.IsCancellationRequested || client.SteamID is not { } steamId) return;
        var self = steamId.ConvertToUInt64();
        if (sender == self || store.Account(id) is not { Enabled: true } config) return;
        var content = string.IsNullOrWhiteSpace(plain) ? text : plain;
        var now = DateTimeOffset.UtcNow;
        if (automaticReplies.Matches(sender, self, text, now) || automaticReplies.Matches(sender, self, content, now)
            || autoJoin.Observe(self.ToString(), JoinSource.PrivateChat, sender.ToString(), string.IsNullOrWhiteSpace(text) ? content : text, config.AutoJoinGroups))
            return;
        if (ReplySettings(sender, self) is null) return;
        var token = stop.Token;
        if (config.AiReplies.PrivateMessages)
            await aiReplyQueue.OfferAsync(sender, content, unified, (batch, cancellation) => SendPrivateReplyAsync(sender, self, batch, useAi: true, cancellation), token);
        else
            await SendPrivateReplyAsync(sender, self, content, useAi: false, token);
    }

    private AccountSettings? ReplySettings(ulong sender, ulong self)
    {
        var current = store.Account(id);
        return client.IsConnected && client.SteamID?.ConvertToUInt64() == self
            && current is { Enabled: true, Afk.Enabled: true }
            && friends.GetFriendRelationship(new SteamID(sender)) == EFriendRelationship.Friend
            && !current.Afk.ExcludedFriends.Contains(sender.ToString())
            && !(current.Afk.QuietHours.Enabled && ScheduleRule.Allows(current.Afk.QuietHours, DateTimeOffset.UtcNow)) ? current : null;
    }

    private async Task SendPrivateReplyAsync(ulong sender, ulong self, string text, bool useAi, CancellationToken token)
    {
        var replyGate = useAi ? aiReplyGate : presetReplyGate;
        var reserved = false;
        var delivered = false;
        try
        {
            if (ReplySettings(sender, self) is not { } config || config.AiReplies.PrivateMessages != useAi) return;
            if (useAi)
            {
                var remaining = replyGate.Remaining(sender, TimeSpan.FromSeconds(config.AiReplies.CooldownSeconds), DateTimeOffset.UtcNow);
                if (remaining > TimeSpan.Zero) await Task.Delay(remaining, token);
                if (ReplySettings(sender, self) is not { AiReplies.PrivateMessages: true } current) return;
                config = current;
            }
            reserved = replyGate.TryReserve(sender, self, true, false, config.Afk, DateTimeOffset.UtcNow, useAi ? config.AiReplies.CooldownSeconds : null);
            if (!reserved) return;
            var replySource = useAi ? "AI" : "preset";
            var reply = useAi ? await AiReplyService.For(store).GenerateAsync(id, config.AiReplies, "friend:" + sender, text, token,
                waitForCapacity: true, preset: reason => { replySource = $"preset, {reason}"; return config.Afk.Message; }) : config.Afk.Message;
            if (string.IsNullOrWhiteSpace(reply)) return;
            await AutomaticReplyDelay.SendAsync(
                () => ReplySettings(sender, self)?.AiReplies.PrivateMessages == useAi,
                async () =>
                {
                    automaticReplies.Record(self, sender, reply, DateTimeOffset.UtcNow);
                    var result = await messages.SendMessage(new CFriendMessages_SendMessage_Request { steamid = sender, chat_entry_type = (int)EChatEntryType.ChatMsg, message = reply, contains_bbcode = false, echo_to_sender = false });
                    var outcome = result.Result;
                    if (outcome != EResult.OK)
                    {
                        events.Add("warning", id, $"Steam returned {outcome} ({(int)outcome}) for an automatic private reply ({replySource}).");
                        return;
                    }
                    delivered = true;
                    events.Add("info", id, $"Sent an automatic private reply ({replySource}).");
                }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { if (!token.IsCancellationRequested) events.Add("warning", id, "AFK reply could not be delivered."); }
        finally
        {
            if (reserved) replyGate.Complete(sender, delivered);
        }
    }
    public async ValueTask DisposeAsync()
    {
        if (disposed) return; disposed = true; password = null; stop.Cancel();
        client.Disconnect();
        if (callbackPump is not null) await callbackPump.WaitAsync(TimeSpan.FromSeconds(3));
        lock (gate) store.Write($"statistics-{id}.json", statistics);
        await autoJoin.StopAsync();
        stop.Dispose();
    }
}
