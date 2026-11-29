using System.Globalization;

namespace HourBoostr.Remastered;

internal sealed record ManagedSteamGroup(string Kind, string Id, string Name, bool ReadOnly = false);
internal sealed record GroupLeaveTarget(string Kind, string Id);
internal sealed record GroupLeaveRequest(Guid RequestId, GroupLeaveTarget[] Groups);
internal sealed record GroupLeaveResult(string Kind, string Id, string Name, string Status);
internal sealed record GroupLeaveProgress(Guid RequestId, int Total, bool Running, GroupLeaveResult[] Results, string? Error);

internal sealed class GroupLeaveBatch
{
    private readonly object gate = new();
    private readonly Queue<Guid> recentRequests = new();
    private GroupLeaveProgress? current;

    public GroupLeaveProgress? Current { get { lock (gate) return current; } }
    public bool Running => Current?.Running == true;

    public GroupLeaveProgress Start(GroupLeaveRequest request,
        Func<GroupLeaveTarget[], Action<GroupLeaveResult>, Task> run)
    {
        var selection = Validate(request);
        lock (gate)
        {
            if (current?.RequestId == request.RequestId) return current;
            if (current?.Running == true) throw new ArgumentException("A group leave request is already running for this account.");
            if (recentRequests.Contains(request.RequestId)) throw new ArgumentException("This group leave request was already submitted.");
            recentRequests.Enqueue(request.RequestId);
            if (recentRequests.Count > 12) recentRequests.Dequeue();
            var progress = new GroupLeaveProgress(request.RequestId, selection.Length, true, [], null);
            current = progress;
            _ = Task.Run(() => Run(selection, run));
            return progress;
        }
    }

    internal static GroupLeaveTarget[] Validate(GroupLeaveRequest request)
    {
        if (request.RequestId == Guid.Empty || request.Groups is not { Length: > 0 and <= 2000 })
            throw new ArgumentException("Select between 1 and 2,000 Steam groups before leaving.");
        foreach (var group in request.Groups)
        {
            if (group is null || group.Kind is not ("chat" or "community") ||
                !ulong.TryParse(group.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0 ||
                group.Id != id.ToString(CultureInfo.InvariantCulture) || group.Kind == "community" && !GroupInvitation.IsClan(id))
                throw new ArgumentException("The selection contains an invalid Steam group.");
        }
        return request.Groups.Distinct().ToArray();
    }

    private async Task Run(GroupLeaveTarget[] selection, Func<GroupLeaveTarget[], Action<GroupLeaveResult>, Task> run)
    {
        string? error = null;
        try
        {
            await run(selection, result =>
            {
                lock (gate) current = current! with { Results = [.. current.Results, result] };
            });
        }
        catch (GroupJoinException failure) { error = failure.Message; }
        catch (OperationCanceledException) { error = "Steam disconnected or the group leave request timed out. Refresh before retrying."; }
        catch (Exception) { error = "Steam could not confirm all selected departures. Refresh before retrying."; }
        lock (gate) current = current! with { Running = false, Error = error };
    }
}
