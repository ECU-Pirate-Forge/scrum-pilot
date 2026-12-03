namespace ScrumPilot.Shared.Models;

public enum DependencySuggestionState { Pending, Running, Ready, Failed, Stale }
public enum DependencySuggestionDecision { Pending, Accepted, Rejected }

public sealed record DependencySuggestionDto(int Id, int DependentId, string DependentLabel,
    int PrerequisiteId, string PrerequisiteLabel, string Reason, DependencySuggestionDecision Decision);
public sealed record DependencySuggestionRunDto(int Id, int? SprintId, int? SourceId,
    long GraphRevision, DependencySuggestionState State, string? Error,
    DependencySuggestionDto[] Suggestions);
public sealed record ReviewDependencySuggestionsRequest(int RunId, int[] AcceptIds, int[] RejectIds,
    bool ReplaceExisting, long ExpectedRevision);
