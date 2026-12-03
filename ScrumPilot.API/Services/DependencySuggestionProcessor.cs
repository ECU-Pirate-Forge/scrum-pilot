using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ScrumPilot.Data.Context;
using ScrumPilot.Shared.Models;

namespace ScrumPilot.API.Services;

public sealed record DependencyAiSuggestion(int DependentId, int PrerequisiteId, string Reason);
public sealed record DependencyAiOutput(DependencyAiSuggestion[] Suggestions);

public sealed class DependencySuggestionProcessor(
    OrganizationContext db, PlanningInferenceSession inference, LocalPlanningAi ai,
    ProjectWorkNotifier notifier, ILogger<DependencySuggestionProcessor> logger)
{
    private const string Instructions = """
        Suggest only real prerequisite relationships among the supplied work items.
        Each suggestion must involve the source item and one candidate.
        Return {"suggestions":[{"dependentId":1,"prerequisiteId":2,"reason":"short explanation"}]}.
        An arrow points from prerequisite to dependent. Parent/child containment and a shared
        problem do not themselves imply an execution dependency. Do not invent identifiers.
        """;

    public async Task ProcessAsync(DependencySuggestionTicket ticket, CancellationToken ct)
    {
        DependencySuggestionRun? run = null;
        for (var attempt = 0; attempt < 20 && run is null; attempt++)
        {
            run = await db.DependencySuggestionRuns.SingleOrDefaultAsync(item =>
                item.ProjectId == ticket.ProjectId && item.DependencySuggestionRunId == ticket.RunId, ct);
            if (run is null) await Task.Delay(250, ct);
        }
        if (run is null) return;
        if (run.State != DependencySuggestionState.Pending || run.ActorId != ticket.ActorId
            || run.MembershipInstanceId != ticket.MembershipInstanceId || run.StorageKey != ticket.StorageKey
            || run.OperationId != ticket.OperationId) return;

        await using (var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct))
        {
            await db.AcquirePlanningPolicyLockAsync(ticket.ProjectId, ct);
            await db.Entry(run).ReloadAsync(ct);
            if (run.State != DependencySuggestionState.Pending) return;
            var revision = await RevisionAsync(ticket.ProjectId, ct);
            if (revision != run.GraphRevision)
            {
                run.State = DependencySuggestionState.Stale;
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                await notifier.NotifyAsync(ticket.ProjectId, revision, ct);
                return;
            }
            run.State = DependencySuggestionState.Running;
            run.StartedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        try
        {
            var items = await db.Stories.AsNoTracking().Where(item => item.ProjectId == ticket.ProjectId && !item.IsDraft).ToArrayAsync(ct);
            var links = await db.PbiDependencies.AsNoTracking().Where(item => item.ProjectId == ticket.ProjectId)
                .Select(item => new DependencyLink(item.DependentPbiId, item.PrerequisitePbiId)).ToListAsync(ct);
            links.AddRange(items.Where(item => item.DependsOnPbiId.HasValue)
                .Select(item => new DependencyLink(item.PbiId, item.DependsOnPbiId!.Value)));
            var sources = run.SourcePbiId is int sourceId
                ? items.Where(item => item.PbiId == sourceId).ToArray()
                : items.Where(item => item.SprintId == run.SprintId).ToArray();
            if (run.SourcePbiId.HasValue && sources.Length != 1)
                throw new InvalidOperationException("The selected source is no longer available.");
            var generated = await inference.RunAsync(ticket.ProjectId, () => GenerateAsync(items, sources, links, ct), ct);
            await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            await db.AcquirePlanningPolicyLockAsync(ticket.ProjectId, ct);
            run = await db.DependencySuggestionRuns.SingleAsync(item =>
                item.ProjectId == ticket.ProjectId && item.DependencySuggestionRunId == ticket.RunId, ct);
            var revision = await RevisionAsync(ticket.ProjectId, ct);
            if (run.State != DependencySuggestionState.Running) return;
            if (run.GraphRevision != revision) run.State = DependencySuggestionState.Stale;
            else
            {
                foreach (var candidate in generated)
                    db.DependencySuggestions.Add(new()
                    {
                        ProjectId = ticket.ProjectId,
                        DependencySuggestionRunId = ticket.RunId,
                        DependentPbiId = candidate.DependentId,
                        PrerequisitePbiId = candidate.PrerequisiteId,
                        Reason = candidate.Reason,
                        Decision = DependencySuggestionDecision.Pending
                    });
                run.State = DependencySuggestionState.Ready;
            }
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            await notifier.NotifyAsync(ticket.ProjectId, revision, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (db.HasStorageLease && ex is
            (HttpRequestException or JsonException or ArgumentException or InvalidOperationException or OperationCanceledException or TimeoutException))
        {
            logger.LogWarning(ex, "Local dependency suggestion run {RunId} failed.", ticket.RunId);
            db.ChangeTracker.Clear();
            run = await db.DependencySuggestionRuns.SingleOrDefaultAsync(item =>
                item.ProjectId == ticket.ProjectId && item.DependencySuggestionRunId == ticket.RunId, CancellationToken.None);
            if (run?.State == DependencySuggestionState.Running)
            {
                run.State = DependencySuggestionState.Failed;
                run.Error = "Unable to generate dependency suggestions. Check local AI availability and retry.";
                await db.SaveChangesAsync(CancellationToken.None);
                await notifier.NotifyAsync(ticket.ProjectId, run.GraphRevision, CancellationToken.None);
            }
        }
    }

    private async Task<DependencyAiSuggestion[]> GenerateAsync(ProductBacklogItem[] items, ProductBacklogItem[] sources,
        List<DependencyLink> links, CancellationToken ct)
    {
        var result = new Dictionary<(int Dependent, int Prerequisite), DependencyAiSuggestion>();
        var byId = items.ToDictionary(item => item.PbiId);
        foreach (var source in sources.OrderBy(item => item.PbiId))
        {
            var candidates = items.Where(item => item.PbiId != source.PbiId
                && (item.Type == PbiType.Story) == (source.Type == PbiType.Story)).OrderBy(item => item.PbiId).ToArray();
            var chunks = new Queue<ProductBacklogItem[]>(candidates.Chunk(8));
            while (chunks.TryDequeue(out var chunk))
            {
                var ids = chunk.Select(item => item.PbiId).Append(source.PbiId).ToHashSet();
                var input = new
                {
                    Source = Input(source),
                    Candidates = chunk.Select(Input).ToArray(),
                    Dependencies = links.Where(link => ids.Contains(link.DependentId) && ids.Contains(link.PrerequisiteId)).Distinct().ToArray()
                };
                if (Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(input)) > 150 * 1024)
                {
                    if (chunk.Length == 1) throw new ArgumentException("The dependency context is too large for local inference.");
                    chunks.Enqueue(chunk[..(chunk.Length / 2)]);
                    chunks.Enqueue(chunk[(chunk.Length / 2)..]);
                    continue;
                }
                var output = await ai.GenerateAsync<DependencyAiOutput>(Instructions, input, ct);
                if (output.Suggestions is null || output.Suggestions.Length > 100)
                    throw new ArgumentException("Local AI returned an invalid suggestion list.");
                foreach (var candidate in output.Suggestions)
                {
                    if (candidate is null || !ids.Contains(candidate.DependentId) || !ids.Contains(candidate.PrerequisiteId)
                        || candidate.DependentId == candidate.PrerequisiteId
                        || candidate.DependentId != source.PbiId && candidate.PrerequisiteId != source.PbiId
                        || !byId.ContainsKey(candidate.DependentId) || !byId.ContainsKey(candidate.PrerequisiteId)
                        || string.IsNullOrWhiteSpace(candidate.Reason) || candidate.Reason.Length > 1000)
                        throw new ArgumentException("Local AI returned an invalid dependency suggestion.");
                    if (DependencyGraphEvaluator.Evaluate(items,
                        links.Append(new(candidate.DependentId, candidate.PrerequisiteId))).HasCycle)
                        throw new ArgumentException("Local AI proposed a cyclic dependency.");
                    result.TryAdd((candidate.DependentId, candidate.PrerequisiteId), candidate);
                }
            }
        }
        return result.Values.ToArray();
    }

    private static object Input(ProductBacklogItem item) => new
    {
        item.PbiId,
        item.ProjectNumber,
        item.Type,
        item.Title,
        item.Description,
        item.ParentStoryId,
        item.ProblemStatementId,
        item.SprintId,
        item.Status
    };

    private async Task<long> RevisionAsync(int projectId, CancellationToken ct) =>
        await db.ProjectGraphStates.AsNoTracking().Where(item => item.ProjectId == projectId)
            .Select(item => item.Revision).SingleOrDefaultAsync(ct);
}
