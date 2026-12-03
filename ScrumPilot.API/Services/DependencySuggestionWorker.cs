using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using ScrumPilot.API.Authorization;
using ScrumPilot.Data.Context;
using ScrumPilot.Data.Tenancy;

namespace ScrumPilot.API.Services;

public sealed class DependencySuggestionWorker(
    IServiceScopeFactory scopes, DependencySuggestionQueue queue, ILogger<DependencySuggestionWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var ticket in queue.ReadAllAsync(stoppingToken))
        {
            if (!queue.Begin(ticket)) continue;
            try { await RunAsync(ticket, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Dependency suggestion run {RunId} failed.", ticket.RunId); }
            finally { queue.End(ticket); }
        }
    }

    private async Task RunAsync(DependencySuggestionTicket ticket, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var control = services.GetRequiredService<ControlPlaneContext>();
        var authorized = await control.OrganizationMemberships.AsNoTracking().AnyAsync(item =>
            item.OrganizationId == ticket.OrganizationId && item.UserId == ticket.ActorId
            && item.MembershipInstanceId == ticket.MembershipInstanceId && item.Organization!.DeletedAt == null
            && item.Organization.StorageState == "Active" && !item.Organization.RestorePending
            && item.Organization.StorageKey == ticket.StorageKey && item.Organization.OperationId == ticket.OperationId, ct);
        if (!authorized)
        {
            logger.LogWarning("Dependency suggestion run {RunId} was not resumed because authorization or storage changed.", ticket.RunId);
            return;
        }
        services.GetRequiredService<TenantSelection>().OrganizationId = ticket.OrganizationId;
        var accessor = services.GetRequiredService<IHttpContextAccessor>();
        var previous = accessor.HttpContext;
        accessor.HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, ticket.ActorId)], "DependencySuggestion"))
        };
        try
        {
            var access = services.GetRequiredService<IOrganizationAccessService>();
            if (!await access.CanAccessProjectAsync(ticket.ActorId, ticket.ProjectId, ct))
            {
                logger.LogWarning("Dependency suggestion run {RunId} was not resumed because project access changed.", ticket.RunId);
                return;
            }
            var processor = services.GetRequiredService<DependencySuggestionProcessor>();
            await processor.ProcessAsync(ticket, ct);
        }
        finally { accessor.HttpContext = previous; }
    }
}
