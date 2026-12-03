using Microsoft.EntityFrameworkCore;
using ScrumPilot.Shared.Models;

namespace ScrumPilot.Data.Context;

internal sealed class ProjectWorkNumberCounter
{
    public int ProjectId { get; set; }
    public int StoryNumber { get; set; }
    public int TaskNumber { get; set; }
    public int ProblemNumber { get; set; }
}

public sealed partial class OrganizationContext
{
    private async Task AllocateWorkNumbersAsync(CancellationToken ct)
    {
        var items = ChangeTracker.Entries<ProductBacklogItem>().Where(entry =>
            entry.State == EntityState.Added || entry.State == EntityState.Modified
            && (entry.Property(item => item.Type).OriginalValue == PbiType.Task)
                != (entry.Entity.Type == PbiType.Task)).ToArray();
        var problems = ChangeTracker.Entries<ProblemStatement>()
            .Where(entry => entry.State == EntityState.Added).ToArray();

        foreach (var entry in ChangeTracker.Entries<ProductBacklogItem>().Where(entry =>
                     entry.State == EntityState.Modified && entry.Property(item => item.ProjectNumber).IsModified))
            throw new InvalidOperationException("Project work numbers cannot be edited.");
        foreach (var entry in ChangeTracker.Entries<ProblemStatement>().Where(entry =>
                     entry.State == EntityState.Modified && entry.Property(item => item.ProjectNumber).IsModified))
            throw new InvalidOperationException("Project work numbers cannot be edited.");

        var projectIds = items.Select(entry => entry.Entity.ProjectId)
            .Concat(problems.Select(entry => entry.Entity.ProjectId)).Distinct().Order().ToArray();
        foreach (var projectId in projectIds)
        {
            if (projectId <= 0) throw new InvalidOperationException("Save the project before creating numbered work.");
            await AcquireProjectLockAsync("planning", projectId, ct);
            var counter = await Set<ProjectWorkNumberCounter>().SingleOrDefaultAsync(item => item.ProjectId == projectId, ct);
            if (counter is null)
            {
                counter = new() { ProjectId = projectId };
                Add(counter);
            }
            foreach (var entry in items.Where(entry => entry.Entity.ProjectId == projectId))
                entry.Entity.ProjectNumber = entry.Entity.Type == PbiType.Task
                    ? checked(++counter.TaskNumber) : checked(++counter.StoryNumber);
            foreach (var entry in problems.Where(entry => entry.Entity.ProjectId == projectId))
                entry.Entity.ProjectNumber = checked(++counter.ProblemNumber);
        }
    }

    private bool NeedsWorkNumbers() => ChangeTracker.Entries<ProductBacklogItem>().Any(entry =>
        entry.State == EntityState.Added || entry.State == EntityState.Modified
        && ((entry.Property(item => item.Type).OriginalValue == PbiType.Task) != (entry.Entity.Type == PbiType.Task)
            || entry.Property(item => item.ProjectNumber).IsModified))
        || ChangeTracker.Entries<ProblemStatement>().Any(entry => entry.State == EntityState.Added
            || entry.State == EntityState.Modified && entry.Property(item => item.ProjectNumber).IsModified);
}
