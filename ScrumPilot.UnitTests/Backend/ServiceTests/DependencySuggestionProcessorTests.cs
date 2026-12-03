using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using ScrumPilot.API.Authorization;
using ScrumPilot.API.Configuration;
using ScrumPilot.API.Controllers;
using ScrumPilot.API.Hubs;
using ScrumPilot.API.Services;
using ScrumPilot.Data.Context;
using ScrumPilot.Data.Tenancy;
using ScrumPilot.Shared.Models;
using Xunit;

namespace ScrumPilot.UnitTests.Backend.ServiceTests;

public sealed class DependencySuggestionProcessorTests : IAsyncLifetime
{
    private PlanningSqlFixture _fixture = default!;
    private ProjectDependencyService _dependencies = default!;
    private DependencySuggestionQueue _queue = default!;
    private ProjectWorkNotifier _notifier = default!;
    private DependencySuggestionScheduler _scheduler = default!;
    private ICurrentUser _user = default!;
    private int _project;

    public async ValueTask InitializeAsync()
    {
        _fixture = await PlanningSqlFixture.CreateAsync();
        var project = new Project { OrganizationId = _fixture.Organization.OrganizationId, ProjectName = "Suggestions" };
        _fixture.Db.Projects.Add(project);
        await _fixture.Db.SaveChangesAsync();
        _project = project.ProjectId;
        _user = Substitute.For<ICurrentUser>();
        _user.UserId.Returns("owner");
        _queue = new(NullLogger<DependencySuggestionQueue>.Instance);
        _scheduler = new(_fixture.Db, _fixture.Control, _fixture.Selection, _user, _queue);
        _notifier = new(Substitute.For<IHubContext<ProjectWorkHub>>(), new ProjectWorkSubscriptions(),
            _fixture.Access, NullLogger<ProjectWorkNotifier>.Instance, _fixture.Selection);
        _dependencies = new(_fixture.Db, _notifier, _fixture.Registry, _user, suggestions: _scheduler);
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task GenerationReleasesStorageAndStoresOnlyAdvisorySuggestions()
    {
        var (source, prerequisite, ticket) = await SeedAsync();
        using var chat = new TestChat((_, _) =>
        {
            Assert.False(_fixture.Db.HasStorageLease);
            return Task.FromResult(JsonSerializer.Serialize(new DependencyAiOutput(
                [new(source, prerequisite, "Finish the prerequisite first.")]), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        });
        await Processor(chat).ProcessAsync(ticket, default);
        Assert.True(_fixture.Db.HasStorageLease);
        Assert.Equal(DependencySuggestionState.Ready, (await RunAsync(ticket)).State);
        var suggestion = await _fixture.Db.DependencySuggestions.SingleAsync();
        Assert.Equal((source, prerequisite, DependencySuggestionDecision.Pending),
            (suggestion.DependentPbiId, suggestion.PrerequisitePbiId, suggestion.Decision));
        Assert.Empty(await _fixture.Db.PbiDependencies.ToArrayAsync());
    }

    [Fact]
    public async Task LocalAiFailureIsRecordedWithoutChangingSavedWork()
    {
        var (_, _, ticket) = await SeedAsync();
        using var chat = new TestChat((_, _) => throw new HttpRequestException("Local model unavailable"));
        await Processor(chat).ProcessAsync(ticket, default);
        Assert.Equal(DependencySuggestionState.Failed, (await RunAsync(ticket)).State);
        Assert.Equal(2, await _fixture.Db.Stories.CountAsync());
        Assert.Empty(await _fixture.Db.PbiDependencies.ToArrayAsync());
    }

    [Fact]
    public async Task InvalidAiIdentifiersFailTheRunWithoutCreatingEdges()
    {
        var (source, _, ticket) = await SeedAsync();
        using var chat = new TestChat((_, _) => Task.FromResult(JsonSerializer.Serialize(
            new DependencyAiOutput([new(source, int.MaxValue, "Invented")]),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))));
        await Processor(chat).ProcessAsync(ticket, default);
        Assert.Equal(DependencySuggestionState.Failed, (await RunAsync(ticket)).State);
        Assert.Empty(await _fixture.Db.DependencySuggestions.ToArrayAsync());
        Assert.Empty(await _fixture.Db.PbiDependencies.ToArrayAsync());
    }

    [Fact]
    public async Task AllEligibleCandidatesAreIncludedAcrossBatches()
    {
        var (source, prerequisite, ticket) = await SeedAsync();
        var extra = Enumerable.Range(1, 10).Select(index =>
            new ProductBacklogItem { ProjectId = _project, Title = $"Candidate {index}", Type = PbiType.Task }).ToArray();
        _fixture.Db.Stories.AddRange(extra);
        await _fixture.Db.SaveChangesAsync();
        var seen = new HashSet<int>();
        var calls = 0;
        using var chat = new TestChat((messages, _) =>
        {
            calls++;
            using var input = JsonDocument.Parse(messages.Last().Text!);
            foreach (var item in input.RootElement.GetProperty("candidates").EnumerateArray())
                seen.Add(item.GetProperty("pbiId").GetInt32());
            return Task.FromResult("""{"suggestions":[]}""");
        });
        await Processor(chat).ProcessAsync(ticket, default);
        Assert.Equal(DependencySuggestionState.Ready, (await RunAsync(ticket)).State);
        Assert.True(calls > 1);
        Assert.True(seen.SetEquals(extra.Select(item => item.PbiId).Append(prerequisite)));
        Assert.DoesNotContain(source, seen);
    }

    [Fact]
    public async Task RevokedMembershipCannotPersistInferenceResults()
    {
        var (source, prerequisite, ticket) = await SeedAsync();
        using var chat = new TestChat(async (_, _) =>
        {
            var membership = await _fixture.Control.OrganizationMemberships.SingleAsync();
            _fixture.Control.Remove(membership);
            await _fixture.Control.SaveChangesAsync();
            return JsonSerializer.Serialize(new DependencyAiOutput([new(source, prerequisite, "Prerequisite")]),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
        });
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Processor(chat).ProcessAsync(ticket, default));
        Assert.False(_fixture.Db.HasStorageLease);
        await using var verify = _fixture.NewContext();
        Assert.Empty(await verify.DependencySuggestions.ToArrayAsync());
    }

    [Fact]
    public async Task GraphChangesDuringInferenceMakeSuggestionsStale()
    {
        var (source, prerequisite, ticket) = await SeedAsync();
        using var chat = new TestChat(async (_, ct) =>
        {
            await using var writer = _fixture.NewContext();
            var item = await writer.Stories.SingleAsync(item => item.PbiId == prerequisite, ct);
            item.Title = "Changed while generating";
            await new ProjectDependencyService(writer, _notifier, _fixture.Registry).SaveAsync(ct);
            return JsonSerializer.Serialize(new DependencyAiOutput([new(source, prerequisite, "Prerequisite")]),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
        });
        await Processor(chat).ProcessAsync(ticket, default);
        Assert.Equal(DependencySuggestionState.Stale, (await RunAsync(ticket)).State);
        Assert.Empty(await _fixture.Db.DependencySuggestions.ToArrayAsync());
    }

    [Fact]
    public async Task OuterTransactionsWakeSuggestionsOnlyAfterCommit()
    {
        await using var transaction = await _fixture.Db.Database.BeginTransactionAsync();
        _fixture.Db.Stories.Add(new() { ProjectId = _project, Title = "New task", Type = PbiType.Task });
        await _dependencies.SaveAsync(default);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var reader = _queue.ReadAllAsync(cancellation.Token).GetAsyncEnumerator();
        var next = reader.MoveNextAsync().AsTask();
        Assert.False(next.IsCompleted);
        await transaction.CommitAsync();
        _dependencies.NotifyCommitted();
        Assert.True(await next);
        Assert.Equal(_project, reader.Current.ProjectId);
        Assert.True(await _fixture.Db.DependencySuggestionRuns.AnyAsync(item =>
            item.DependencySuggestionRunId == reader.Current.RunId));
    }

    [Fact]
    public async Task CommittingDraftSchedulesSuggestionsButOtherEditsDoNot()
    {
        var item = new ProductBacklogItem { ProjectId = _project, Title = "Draft", Type = PbiType.Task, IsDraft = true };
        _fixture.Db.Stories.Add(item);
        await _dependencies.SaveAsync(default);
        Assert.Empty(await _fixture.Db.DependencySuggestionRuns.ToArrayAsync());
        item.IsDraft = false;
        await _dependencies.SaveAsync(default);
        Assert.Single(await _fixture.Db.DependencySuggestionRuns.ToArrayAsync());
        item.Priority = PbiPriority.High;
        await _dependencies.SaveAsync(default);
        Assert.Single(await _fixture.Db.DependencySuggestionRuns.ToArrayAsync());
        item.Title = "Changed";
        await _dependencies.SaveAsync(default);
        Assert.Equal(2, await _fixture.Db.DependencySuggestionRuns.CountAsync());
        Assert.Single(await _fixture.Db.DependencySuggestionRuns.Where(run => run.State == DependencySuggestionState.Pending).ToArrayAsync());
    }

    [Fact]
    public async Task SprintScanSupportsAnEmptyProjectAndReportsItsCompletedRun()
    {
        var sprint = new Sprint { ProjectId = _project, SprintTitle = "Empty sprint" };
        _fixture.Db.Sprints.Add(sprint);
        await _fixture.Db.SaveChangesAsync();
        var controller = new DependenciesController(_user, _fixture.Access, _dependencies, _fixture.Db, _scheduler, _fixture.Selection);
        Assert.IsType<AcceptedResult>(await controller.ScanSuggestions(_project, sprint.SprintId, default));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var reader = _queue.ReadAllAsync(cancellation.Token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        using var chat = new TestChat((_, _) => throw new InvalidOperationException("No inference should be needed."));
        await Processor(chat).ProcessAsync(reader.Current, default);
        var result = Assert.IsType<OkObjectResult>(await controller.Suggestions(_project, sprint.SprintId, default));
        var run = Assert.Single(Assert.IsType<DependencySuggestionRunDto[]>(result.Value));
        Assert.Equal(DependencySuggestionState.Ready, run.State);
        Assert.Empty(run.Suggestions);
    }

    [Fact]
    public async Task NonmemberCannotScanOrReadSuggestions()
    {
        var outsider = Substitute.For<ICurrentUser>();
        outsider.UserId.Returns("outsider");
        var controller = new DependenciesController(outsider, _fixture.Access, _dependencies, _fixture.Db, _scheduler, _fixture.Selection);
        Assert.IsType<NotFoundResult>(await controller.ScanSuggestions(_project, 1, default));
        Assert.IsType<NotFoundResult>(await controller.Suggestions(_project, 1, default));
        Assert.Empty(await _fixture.Db.DependencySuggestionRuns.ToArrayAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkerDoesNotOpenWorkAfterMembershipReplacementOrProjectRevocation(bool replaceMembership)
    {
        var (_, _, ticket) = await SeedAsync();
        if (replaceMembership)
        {
            var membership = await _fixture.Control.OrganizationMemberships.SingleAsync();
            _fixture.Control.Remove(membership);
            await _fixture.Control.SaveChangesAsync();
            _fixture.Control.OrganizationMemberships.Add(new()
            {
                OrganizationId = _fixture.Organization.OrganizationId,
                UserId = "owner",
                Role = OrganizationRole.Owner
            });
            await _fixture.Control.SaveChangesAsync();
        }
        var access = Substitute.For<IOrganizationAccessService>();
        access.CanAccessProjectAsync("owner", _project, Arg.Any<CancellationToken>()).Returns(false);
        var opened = 0;
        var services = new ServiceCollection().AddHttpContextAccessor()
            .AddScoped(_ => _fixture.NewControl())
            .AddScoped<TenantSelection>()
            .AddSingleton(access)
            .AddScoped<DependencySuggestionProcessor>(_ =>
            {
                opened++;
                throw new InvalidOperationException("Unauthorized work storage was opened.");
            });
        await using var provider = services.BuildServiceProvider();
        var log = new WarningLog();
        using var worker = new DependencySuggestionWorker(provider.GetRequiredService<IServiceScopeFactory>(), _queue, log);
        await worker.StartAsync(default);
        _queue.Wake(ticket);
        await log.Warning.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await worker.StopAsync(default);
        Assert.Equal(0, opened);
        if (replaceMembership)
            await access.DidNotReceive().CanAccessProjectAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        else
            await access.Received().CanAccessProjectAsync("owner", _project, Arg.Any<CancellationToken>());
    }

    private async Task<(int Source, int Prerequisite, DependencySuggestionTicket Ticket)> SeedAsync()
    {
        var source = new ProductBacklogItem { ProjectId = _project, Title = "Dependent", Type = PbiType.Task };
        var prerequisite = new ProductBacklogItem { ProjectId = _project, Title = "Prerequisite", Type = PbiType.Task };
        _fixture.Db.Stories.AddRange(source, prerequisite);
        await _dependencies.SaveAsync(default);
        var run = await _fixture.Db.DependencySuggestionRuns.SingleAsync(item => item.SourcePbiId == source.PbiId);
        return (source.PbiId, prerequisite.PbiId, new(_fixture.Organization.OrganizationId, _project,
            run.DependencySuggestionRunId, run.ActorId, run.MembershipInstanceId, run.StorageKey, run.OperationId));
    }

    private Task<DependencySuggestionRun> RunAsync(DependencySuggestionTicket ticket) =>
        _fixture.Db.DependencySuggestionRuns.AsNoTracking().SingleAsync(item => item.DependencySuggestionRunId == ticket.RunId);

    private DependencySuggestionProcessor Processor(IChatClient chat) => new(_fixture.Db, _fixture.Inference,
        new LocalPlanningAi(chat, new AiOptions { Model = "local-test" }), _notifier,
        NullLogger<DependencySuggestionProcessor>.Instance);

    private sealed class TestChat(Func<IEnumerable<ChatMessage>, CancellationToken, Task<string>> respond) : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            new(new ChatMessage(ChatRole.Assistant, await respond(messages, cancellationToken)));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class WarningLog : ILogger<DependencySuggestionWorker>
    {
        public TaskCompletionSource Warning { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warning.TrySetResult();
        }
    }
}
