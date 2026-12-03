using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ScrumPilot.API.Authorization;
using ScrumPilot.API.Services;
using ScrumPilot.Data.Context;
using ScrumPilot.Data.Tenancy;
using ScrumPilot.Shared.Models;

namespace ScrumPilot.API.Controllers;

[ApiController]
[Route("api/organizations/{organizationId:int}/projects/{projectId:int}")]
[ServiceFilter(typeof(PlanningErrorFilter))]
public sealed class DependenciesController(ICurrentUser user, IOrganizationAccessService access,
    ProjectDependencyService dependencies, OrganizationContext db,
    DependencySuggestionScheduler? suggestions = null, TenantSelection? selection = null) : ProjectPlanningControllerBase(user, access)
{
    [HttpGet("dependency-graph")]
    [HttpGet("sprints/{sprintId:int}/dependency-graph")]
    public async Task<ActionResult<DependencyGraphDto>> Get(int projectId, int? sprintId, CancellationToken ct)
    {
        if (!await CanRead(projectId, ct)) return NotFound();
        if (sprintId.HasValue && !await db.Sprints.AnyAsync(sprint => sprint.ProjectId == projectId && sprint.SprintId == sprintId, ct))
            return NotFound();
        return Ok(await dependencies.ReadAsync(projectId, sprintId, ct));
    }

    [HttpPut("dependencies")]
    public async Task<IActionResult> Set(int projectId, SetDependenciesRequest request, CancellationToken ct)
    {
        if (!await CanRead(projectId, ct)) return NotFound();
        await dependencies.SetAsync(projectId, request, ct);
        return NoContent();
    }

    [HttpPost("dependencies/review")]
    public async Task<IActionResult> Review(int projectId, ReviewDependencyRequest request, CancellationToken ct)
    {
        if (!await CanRead(projectId, ct)) return NotFound();
        await dependencies.ReviewAsync(projectId, request, Actor, ct);
        return NoContent();
    }

    [HttpGet("dependency-reviews")]
    public async Task<IActionResult> Reviews(int projectId, CancellationToken ct)
    {
        if (!await CanRead(projectId, ct)) return NotFound();
        return Ok(await db.DependencyReviews.AsNoTracking().Where(review => review.ProjectId == projectId
            && review.ReviewedRevision != review.InvalidationRevision).ToListAsync(ct));
    }

    [HttpGet("sprints/{sprintId:int}/dependency-suggestions")]
    public async Task<IActionResult> Suggestions(int projectId, int sprintId, CancellationToken ct)
    {
        if (!await CanRead(projectId, ct)) return NotFound();
        if (!await db.Sprints.AnyAsync(item => item.ProjectId == projectId && item.SprintId == sprintId, ct)) return NotFound();
        var scheduler = suggestions ?? throw new InvalidOperationException("Dependency suggestions are unavailable.");
        await scheduler.WakePendingAsync(projectId, ct);
        var items = await db.Stories.AsNoTracking().Where(item => item.ProjectId == projectId).ToArrayAsync(ct);
        var byId = items.ToDictionary(item => item.PbiId);
        var ids = items.Where(item => item.SprintId == sprintId).Select(item => item.PbiId).ToArray();
        var runs = await db.DependencySuggestionRuns.AsNoTracking().Where(run => run.ProjectId == projectId
            && (run.SprintId == sprintId || run.SourcePbiId.HasValue && ids.Contains(run.SourcePbiId.Value)))
            .OrderByDescending(run => run.DependencySuggestionRunId).ToArrayAsync(ct);
        var runIds = runs.Select(run => run.DependencySuggestionRunId).ToArray();
        var candidates = await db.DependencySuggestions.AsNoTracking().Where(item => item.ProjectId == projectId
            && runIds.Contains(item.DependencySuggestionRunId)).ToArrayAsync(ct);
        var revision = await db.ProjectGraphStates.AsNoTracking().Where(item => item.ProjectId == projectId)
            .Select(item => item.Revision).SingleOrDefaultAsync(ct);
        var organizationId = selection?.OrganizationId ?? throw new InvalidOperationException("An organization is required.");
        return Ok(runs.Select(run => new DependencySuggestionRunDto(run.DependencySuggestionRunId, run.SprintId,
            run.SourcePbiId, run.GraphRevision,
            run.GraphRevision != revision ? DependencySuggestionState.Stale
                : run.State == DependencySuggestionState.Running && run.StartedAt < DateTime.UtcNow.AddMinutes(-6)
                  && !scheduler.IsActive(organizationId, run) ? DependencySuggestionState.Failed : run.State,
            run.Error,
            candidates.Where(item => item.DependencySuggestionRunId == run.DependencySuggestionRunId)
                .Select(item => new DependencySuggestionDto(item.DependencySuggestionId, item.DependentPbiId,
                    Label(item.DependentPbiId), item.PrerequisitePbiId, Label(item.PrerequisitePbiId),
                    item.Reason, item.Decision)).ToArray())).ToArray());

        string Label(int id) => byId.TryGetValue(id, out var item)
            ? $"{item.Type} #{item.ProjectNumber}: {item.Title}" : "Unavailable work item";
    }

    [HttpPost("sprints/{sprintId:int}/dependency-suggestions")]
    public async Task<IActionResult> ScanSuggestions(int projectId, int sprintId, CancellationToken ct)
    {
        if (!await CanRead(projectId, ct)) return NotFound();
        if (!await db.Sprints.AnyAsync(item => item.ProjectId == projectId && item.SprintId == sprintId, ct)) return NotFound();
        return await ScheduleAsync(projectId, [], sprintId, ct);
    }

    [HttpPost("dependency-suggestions/{runId:int}/retry")]
    public async Task<IActionResult> RetrySuggestions(int projectId, int runId, CancellationToken ct)
    {
        if (!await CanRead(projectId, ct)) return NotFound();
        var run = await db.DependencySuggestionRuns.AsNoTracking().SingleOrDefaultAsync(item =>
            item.ProjectId == projectId && item.DependencySuggestionRunId == runId, ct);
        if (run is null) return NotFound();
        var scheduler = suggestions ?? throw new InvalidOperationException("Dependency suggestions are unavailable.");
        if (scheduler.IsActive(selection?.OrganizationId ?? 0, run))
            throw new InvalidOperationException("This suggestion run is still in progress.");
        return await ScheduleAsync(projectId, run.SourcePbiId is int id ? [id] : [], run.SprintId, ct);
    }

    [HttpPost("dependency-suggestions/review")]
    public async Task<IActionResult> ReviewSuggestions(int projectId, ReviewDependencySuggestionsRequest request, CancellationToken ct)
    {
        if (!await CanRead(projectId, ct)) return NotFound();
        await dependencies.ReviewSuggestionsAsync(projectId, request, ct);
        return NoContent();
    }

    private async Task<IActionResult> ScheduleAsync(int projectId, int[] sourceIds, int? sprintId, CancellationToken ct)
    {
        var scheduler = suggestions ?? throw new InvalidOperationException("Dependency suggestions are unavailable.");
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        await db.AcquirePlanningPolicyLockAsync(projectId, ct);
        var revision = await db.ProjectGraphStates.Where(item => item.ProjectId == projectId)
            .Select(item => item.Revision).SingleOrDefaultAsync(ct);
        var tickets = await scheduler.RecordAsync(projectId, revision, sourceIds, sprintId, ct);
        await transaction.CommitAsync(ct);
        scheduler.Wake(tickets);
        return Accepted();
    }
}
