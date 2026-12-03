using System.Threading.Channels;
using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using ScrumPilot.API.Authorization;
using ScrumPilot.Data.Context;
using ScrumPilot.Data.Tenancy;
using ScrumPilot.Shared.Models;

namespace ScrumPilot.API.Services;

public sealed record DependencySuggestionTicket(int OrganizationId, int ProjectId, int RunId,
    string ActorId, Guid MembershipInstanceId, string StorageKey, Guid OperationId);

public sealed class DependencySuggestionQueue(ILogger<DependencySuggestionQueue> logger)
{
    private readonly Channel<DependencySuggestionTicket> _channel = Channel.CreateBounded<DependencySuggestionTicket>(
        new BoundedChannelOptions(1024) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
    private readonly ConcurrentDictionary<(int Organization, int Project, int Run), byte> _active = new();
    private readonly ConcurrentDictionary<(int Organization, int Project, int Run), byte> _scheduled = new();

    public void Wake(DependencySuggestionTicket ticket)
    {
        var key = (ticket.OrganizationId, ticket.ProjectId, ticket.RunId);
        if (!_scheduled.TryAdd(key, 0)) return;
        if (!_channel.Writer.TryWrite(ticket))
        {
            _scheduled.TryRemove(key, out _);
            logger.LogWarning("Dependency suggestion queue is full; run {RunId} can be resumed from the graph.", ticket.RunId);
        }
    }

    public IAsyncEnumerable<DependencySuggestionTicket> ReadAllAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);
    public bool IsActive(DependencySuggestionTicket ticket) =>
        _active.ContainsKey((ticket.OrganizationId, ticket.ProjectId, ticket.RunId));
    public bool Begin(DependencySuggestionTicket ticket) =>
        _active.TryAdd((ticket.OrganizationId, ticket.ProjectId, ticket.RunId), 0);
    public void End(DependencySuggestionTicket ticket)
    {
        _active.TryRemove((ticket.OrganizationId, ticket.ProjectId, ticket.RunId), out _);
        _scheduled.TryRemove((ticket.OrganizationId, ticket.ProjectId, ticket.RunId), out _);
    }
}

public sealed class DependencySuggestionScheduler(
    OrganizationContext db, ControlPlaneContext control, TenantSelection selection,
    ICurrentUser user, DependencySuggestionQueue queue)
{
    public async Task<DependencySuggestionTicket[]> RecordAsync(int projectId, long revision,
        IReadOnlyCollection<int> sourceIds, int? sprintId, CancellationToken ct)
    {
        var organizationId = selection.OrganizationId ?? throw new InvalidOperationException("An organization is required.");
        var actor = user.UserId;
        var membership = await control.OrganizationMemberships.AsNoTracking().SingleAsync(item =>
            item.OrganizationId == organizationId && item.UserId == actor, ct);
        var organization = await control.Organizations.AsNoTracking().SingleAsync(item => item.OrganizationId == organizationId, ct);
        var runs = sourceIds.Count == 0 && sprintId.HasValue
            ? [NewRun(null)] : sourceIds.Distinct().Select(id => NewRun(id)).ToArray();
        foreach (var run in runs)
        {
            var old = await db.DependencySuggestionRuns.Where(item => item.ProjectId == projectId
                && item.SourcePbiId == run.SourcePbiId && item.SprintId == run.SprintId
                && (item.State == DependencySuggestionState.Pending || item.State == DependencySuggestionState.Running
                    || item.State == DependencySuggestionState.Ready)).ToListAsync(ct);
            foreach (var item in old) item.State = DependencySuggestionState.Stale;
            db.DependencySuggestionRuns.Add(run);
        }
        await db.SaveChangesAsync(ct);
        return runs.Select(run => Ticket(organizationId, run)).ToArray();

        DependencySuggestionRun NewRun(int? sourceId) => new()
        {
            ProjectId = projectId,
            SourcePbiId = sourceId,
            SprintId = sprintId,
            GraphRevision = revision,
            ActorId = actor,
            MembershipInstanceId = membership.MembershipInstanceId,
            StorageKey = organization.StorageKey,
            OperationId = organization.OperationId,
            State = DependencySuggestionState.Pending
        };
    }

    public void Wake(IEnumerable<DependencySuggestionTicket> tickets)
    {
        foreach (var ticket in tickets) queue.Wake(ticket);
    }

    public async Task WakePendingAsync(int projectId, CancellationToken ct)
    {
        var organizationId = selection.OrganizationId ?? throw new InvalidOperationException("An organization is required.");
        var runs = await db.DependencySuggestionRuns.AsNoTracking().Where(item => item.ProjectId == projectId
            && item.State == DependencySuggestionState.Pending).ToListAsync(ct);
        Wake(runs.Select(run => Ticket(organizationId, run)));
    }

    public bool IsActive(int organizationId, DependencySuggestionRun run) => queue.IsActive(Ticket(organizationId, run));

    private static DependencySuggestionTicket Ticket(int organizationId, DependencySuggestionRun run) =>
        new(organizationId, run.ProjectId, run.DependencySuggestionRunId, run.ActorId,
            run.MembershipInstanceId, run.StorageKey, run.OperationId);
}
