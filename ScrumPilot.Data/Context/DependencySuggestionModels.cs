using ScrumPilot.Shared.Models;

namespace ScrumPilot.Data.Context;

public sealed class DependencySuggestionRun
{
    public int DependencySuggestionRunId { get; set; }
    public int ProjectId { get; set; }
    public int? SprintId { get; set; }
    public int? SourcePbiId { get; set; }
    public long GraphRevision { get; set; }
    public required string ActorId { get; set; }
    public Guid MembershipInstanceId { get; set; }
    public required string StorageKey { get; set; }
    public Guid OperationId { get; set; }
    public DependencySuggestionState State { get; set; }
    public string? Error { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? StartedAt { get; set; }
}

public sealed class DependencySuggestion
{
    public int DependencySuggestionId { get; set; }
    public int ProjectId { get; set; }
    public int DependencySuggestionRunId { get; set; }
    public int DependentPbiId { get; set; }
    public int PrerequisitePbiId { get; set; }
    public required string Reason { get; set; }
    public DependencySuggestionDecision Decision { get; set; }
}
