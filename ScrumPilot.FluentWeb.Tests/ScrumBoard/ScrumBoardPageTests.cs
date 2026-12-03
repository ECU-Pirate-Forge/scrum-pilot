using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using ScrumPilot.FluentWeb.Components.DependencyChart;
using ScrumPilot.FluentWeb.Components.Pbi;
using ScrumPilot.FluentWeb.Components.ScrumBoard;
using ScrumPilot.FluentWeb.Pages;
using ScrumPilot.FluentWeb.Services;
using ScrumPilot.FluentWeb.Tests.TestHelpers;
using ScrumPilot.Shared.Models;
using Xunit;

namespace ScrumPilot.FluentWeb.Tests.ScrumBoard;

public class ScrumBoardPageTests : FluentFrontendTestBase
{
    public ScrumBoardPageTests()
    {
        Services.GetRequiredService<ProjectStateService>().SetProject(new Project
        {
            ProjectId = 42,
            OrganizationId = 7,
            ProjectName = "Migration"
        });
    }

    [Fact]
    public void Board_renders_lanes_and_cards()
    {
        RegisterBoardData(SampleItems());

        using var cut = Render<ScrumPilot.FluentWeb.Pages.ScrumBoard>();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("To Do", cut.Markup);
            Assert.Contains("In Progress", cut.Markup);
            Assert.Contains("In Review", cut.Markup);
            Assert.Contains("Done", cut.Markup);
            Assert.Contains("Implement board", cut.Markup);
            Assert.Contains("Generate tasks", cut.Markup);
            Assert.Contains("Review API", cut.Markup);
            Assert.Contains("5 SP", cut.Markup);
            Assert.Contains("Flagged", cut.Markup);
            Assert.DoesNotContain("m" + "ud-", cut.Markup, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void Scrum_board_selects_the_first_open_sprint()
    {
        RegisterBoardData(SampleItems());

        using var cut = Render<ScrumPilot.FluentWeb.Pages.ScrumBoard>();

        cut.WaitForAssertion(() =>
        {
            var request = Assert.Single(Http.Requests,
                item => item.Path.EndsWith("/pbi/getnondraftpbis", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("sprintId=10", request.Query);
        });
    }

    [Fact]
    public void Move_to_menu_sends_expected_request_and_updates_lane()
    {
        RegisterBoardData(SampleItems());
        Http.On(HttpMethod.Put, "api/Pbi", (_, body) =>
        {
            var updated = JsonContentToPbi(body!);
            return MockHttpHandler.Json(updated);
        });

        using var cut = Render<ScrumPilot.FluentWeb.Pages.ScrumBoard>();
        cut.WaitForAssertion(() => Assert.Contains("Implement board", cut.Markup));

        var card = cut.FindComponents<BoardCard>().First(c => c.Instance.Item.PbiId == 1);
        card.InvokeAsync(() => card.Instance.RequestMoveAsync(PbiStatus.InProgress));

        cut.WaitForAssertion(() =>
        {
            var request = Assert.Single(Http.RequestsTo(HttpMethod.Put, "api/Pbi"));
            var sent = JsonContentToPbi(request.Body!);
            Assert.Equal(1, sent.PbiId);
            Assert.Equal(PbiStatus.InProgress, sent.Status);
            Assert.Contains("In Progress", cut.FindComponents<BoardLane>().First(l => l.Instance.Lane.Status == PbiStatus.InProgress).Markup);
        });
    }

    [Fact]
    public void Failed_move_rolls_back_to_original_lane()
    {
        RegisterBoardData(SampleItems());
        Http.OnStatus(HttpMethod.Put, "api/Pbi", HttpStatusCode.InternalServerError);

        using var cut = Render<ScrumPilot.FluentWeb.Pages.ScrumBoard>();
        cut.WaitForAssertion(() => Assert.Contains("Implement board", cut.Markup));

        var card = cut.FindComponents<BoardCard>().First(c => c.Instance.Item.PbiId == 1);
        card.Find("article").DragStart(new DragEventArgs());
        var doneLane = cut.FindComponents<BoardLane>().First(l => l.Instance.Lane.Status == PbiStatus.Done);
        doneLane.Find("section").Drop(new DragEventArgs());

        cut.WaitForAssertion(() =>
        {
            Assert.Single(Http.RequestsTo(HttpMethod.Put, "api/Pbi"));
            Assert.DoesNotContain("Could not save the status change", cut.Markup);
            Notifications.Received(1).ShowError("Could not save the status change. The card was returned to its previous column.", "Move failed");
            Assert.Contains("Implement board", cut.FindComponents<BoardLane>().First(l => l.Instance.Lane.Status == PbiStatus.ToDo).Markup);
            Assert.DoesNotContain("Implement board", cut.FindComponents<BoardLane>().First(l => l.Instance.Lane.Status == PbiStatus.Done).Markup);
        });
    }

    [Fact]
    public void Task_checkbox_marks_task_done_and_task_title_opens_editor()
    {
        var items = SampleItems();
        items.Add(new ProductBacklogItem
        {
            PbiId = 3,
            ProjectId = 42,
            ParentStoryId = 1,
            Type = PbiType.Task,
            Title = "Write board tests",
            Status = PbiStatus.ToDo,
            IsDraft = true,
            Priority = PbiPriority.Medium,
            DateCreated = DateTime.UtcNow,
            LastUpdated = DateTime.UtcNow
        });
        RegisterBoardData(items);
        Http.On(HttpMethod.Put, "api/Pbi/3/status", (_, body) =>
        {
            var request = JsonSerializer.Deserialize<PbiStatusUpdateRequest>(
                body!,
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Equal(PbiStatus.Done, request.Status);
            var updated = items.Single(item => item.PbiId == 3);
            updated.Status = request.Status;
            updated.IsDraft = false;
            return MockHttpHandler.Json(updated);
        });

        using var cut = Render<ScrumPilot.FluentWeb.Pages.ScrumBoard>();
        cut.WaitForAssertion(() => Assert.Contains("Write board tests", cut.Markup));

        cut.Find("input[aria-label='Write board tests completed']").Change(true);
        cut.WaitForAssertion(() =>
        {
            var request = Assert.Single(Http.RequestsTo(HttpMethod.Put, "api/Pbi/3/status"));
            var sent = JsonSerializer.Deserialize<PbiStatusUpdateRequest>(
                request.Body!,
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Equal(PbiStatus.Done, sent.Status);
        });

        cut.Find("button.board-card__task-title").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.NotNull(cut.FindComponent<PbiDetailsDialog>());
            Assert.Contains("Edit task", cut.Markup);
            Assert.Contains("Task specification", cut.Markup);
            Assert.Contains("Copy task specification", cut.Markup);
        });
    }

    private void RegisterBoardData(List<ProductBacklogItem> items)
    {
        Http.OnGetJson("api/Sprint", new[]
        {
            new Sprint
            {
                SprintId = 10,
                ProjectId = 42,
                SprintTitle = "Sprint 10",
                IsOpen = true,
                StartDate = DateTime.UtcNow.AddDays(-1),
                EndDate = DateTime.UtcNow.AddDays(5)
            }
        });
        Http.OnGetJson("api/Epic", new[] { new Epic { EpicId = 3, ProjectId = 42, Name = "UI" } });
        Http.OnGetJson("api/user/all", new[] { new UserSummaryDto { Id = "u1", UserName = "Ada Lovelace" } });
        Http.OnGetJson("api/Pbi/getNonDraftPbis", items);
        Http.OnGetJson("api/Pbi/getAllPbis", items);
    }

    private static ProductBacklogItem JsonContentToPbi(string body) =>
        System.Text.Json.JsonSerializer.Deserialize<ProductBacklogItem>(body, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;

    private static List<ProductBacklogItem> SampleItems() =>
    [
        new()
        {
            PbiId = 1,
            ProjectId = 42,
            Title = "Implement board",
            Type = PbiType.Story,
            Status = PbiStatus.ToDo,
            Priority = PbiPriority.High,
            StoryPoints = PbiPoints.Five,
            AssignedToUserId = "u1",
            DateCreated = DateTime.UtcNow,
            LastUpdated = DateTime.UtcNow
        },
        new()
        {
            PbiId = 2,
            ProjectId = 42,
            Title = "Review API",
            Type = PbiType.Task,
            Status = PbiStatus.InReview,
            Priority = PbiPriority.Medium,
            StoryPoints = PbiPoints.Two,
            IsFlagged = true,
            DateCreated = DateTime.UtcNow,
            LastUpdated = DateTime.UtcNow
        }
    ];
}

public class DependencyChartPageTests : FluentFrontendTestBase
{
    public DependencyChartPageTests()
    {
        Services.GetRequiredService<ProjectStateService>().SetProject(new Project
        {
            ProjectId = 42,
            OrganizationId = 7,
            ProjectName = "Migration"
        });
    }

    [Fact]
    public void Dependency_chart_page_passes_sprintId()
    {
        var graph = new DependencyGraphDto(42, 10, 7, SampleItems().Select(item => new DependencyGraphNodeDto(
            item, item.Status == PbiStatus.Done ? "Done" : "Active", item.Status == PbiStatus.Done,
            false, false, false, [], [])).ToArray(), [new(2, 1)], "flowchart LR\nPBI1 --> PBI2", []);
        Http.OnGetJson("api/projects/42/sprints/10/dependency-graph", graph);
        Http.OnGetJson("api/Sprint", new[] { new Sprint { SprintId = 10, ProjectId = 42, SprintTitle = "Sprint 10" } });
        Services.GetRequiredService<NavigationManager>().NavigateTo("/dependency-chart?sprintId=10");

        using var cut = Render<DependencyChartPage>();

        cut.WaitForAssertion(() =>
        {
            var chart = cut.FindComponent<SprintDependencyView>();
            Assert.Equal(10, chart.Instance.Graph.SprintId);
            Assert.Equal(7, chart.Instance.Graph.Revision);
            Assert.Contains("Foundation", cut.Markup);
            Assert.Contains("Dependent work", cut.Markup);
            Assert.DoesNotContain("Arrows run from prerequisite to dependent", cut.Markup);
            Assert.DoesNotContain("Revision 7.", cut.Markup);
        });
    }

    [Theory]
    [InlineData("Live updates connected; periodic reconciliation enabled", false)]
    [InlineData("Live subscription unavailable; periodic reconciliation enabled", true)]
    public void Dependency_chart_hides_connected_status_but_retains_degraded_status(string status, bool visible)
    {
        Services.GetRequiredService<IProjectWorkClient>().Status.Returns(status);
        Http.OnGetJson("api/projects/42/sprints/10/dependency-graph",
            new DependencyGraphDto(42, 10, 7, [], [], "", []));
        Http.OnGetJson("api/Sprint", new[] { new Sprint { SprintId = 10, ProjectId = 42, SprintTitle = "Sprint 10" } });
        Services.GetRequiredService<NavigationManager>().NavigateTo("/dependency-chart?sprintId=10");

        using var cut = Render<DependencyChartPage>();
        cut.WaitForAssertion(() => Assert.Single(cut.FindComponents<SprintDependencyView>()));
        Assert.Equal(visible, cut.Markup.Contains(status, StringComparison.Ordinal));
    }

    [Fact]
    public void MissingOpenSprintRequiresExplicitSelection()
    {
        Http.OnGetJson("api/Sprint", Array.Empty<Sprint>());
        using var cut = Render<DependencyChartPage>();
        cut.WaitForAssertion(() => Assert.Contains("No open sprint is available", cut.Markup));
        Assert.Empty(cut.FindComponents<SprintDependencyView>());
    }

    [Fact]
    public void DependencyChartAutomaticallySelectsFirstOpenSprint()
    {
        var graph = new DependencyGraphDto(42, 10, 1,
            [new(new ProductBacklogItem { PbiId = 1, ProjectId = 42, Title = "Work" }, "Ready", false, true, false, false, [], [])],
            [], "", []);
        Http.OnGetJson("api/Sprint", new[]
        {
            new Sprint { SprintId = 10, ProjectId = 42, SprintTitle = "Open sprint", IsOpen = true },
            new Sprint { SprintId = 11, ProjectId = 42, SprintTitle = "Later sprint", IsOpen = true }
        });
        Http.OnGetJson("api/projects/42/sprints/10/dependency-graph", graph);

        using var cut = Render<DependencyChartPage>();

        cut.WaitForAssertion(() =>
        {
            var chart = cut.FindComponent<SprintDependencyView>();
            Assert.Equal(10, chart.Instance.Graph.SprintId);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DependencySuggestionsHonorTheirDisabledByDefaultFeatureFlag(bool enabled)
    {
        Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<FeatureOptions>>()
            .Value.DependencySuggestions = enabled;
        var graph = new DependencyGraphDto(42, 10, 1,
            [new(new ProductBacklogItem { PbiId = 1, ProjectId = 42, Title = "Work" }, "Ready", false, true, false, false, [], [])],
            [], "", []);

        using var cut = Render<SprintDependencyView>(parameters => parameters.Add(component => component.Graph, graph));

        Assert.Equal(enabled, cut.FindComponents<DependencySuggestions>().Count == 1);
    }

    [Fact]
    public async Task LiveRefreshDoesNotReplaceTheDependencyEditorsExpectedRevision()
    {
        var graph = new DependencyGraphDto(42, 10, 7, SampleItems().Select(item => new DependencyGraphNodeDto(
            item, "Active", false, false, false, false, [], [])).ToArray(), [new(2, 1)], "", []);
        Http.On(HttpMethod.Put, "api/projects/42/dependencies", (_, _) =>
            new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("Reload the changed graph.") });
        Http.On(HttpMethod.Get, "api/Pbi/getNonDraftPbis", (_, _) => MockHttpHandler.Json(SampleItems()));
        using var cut = Render<SprintDependencyView>(parameters => parameters.Add(component => component.Graph, graph));
        cut.FindAll("fluent-button").Last(button => button.TextContent.Trim() == "Dependencies").Click();
        await cut.InvokeAsync(() => cut.Render(parameters => parameters.Add(component => component.Graph,
            graph with { Revision = 8, Edges = [new(2, 1), new(2, 3)] })));
        cut.FindAll("fluent-button").Single(button => button.TextContent.Trim() == "Save dependencies").Click();
        cut.WaitForAssertion(() =>
        {
            var request = Assert.Single(Http.RequestsTo(HttpMethod.Put, "api/projects/42/dependencies"));
            var body = JsonSerializer.Deserialize<SetDependenciesRequest>(request.Body!, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Equal(7, body.ExpectedRevision);
            Notifications.Received(1).ShowError("Reload the changed graph.");
        });
    }

    [Fact]
    public void ReadyFilterRetainsPrerequisiteContextInDiagramButNotFilteredTable()
    {
        var ready = new ProductBacklogItem { PbiId = 1, ProjectId = 42, Title = "Ready work" };
        var blocked = new ProductBacklogItem { PbiId = 2, ProjectId = 42, Title = "Blocked work" };
        var done = new ProductBacklogItem { PbiId = 3, ProjectId = 42, Title = "Completed prerequisite", Status = PbiStatus.Done };
        var graph = new DependencyGraphDto(42, 10, 1,
            [new(ready, "Ready", false, true, true, false, [], []),
             new(blocked, "Blocked", false, false, false, false, [4], []),
             new(done, "Done", true, false, false, false, [], [])], [new(1, 3)], "", []);
        using var cut = Render<SprintDependencyView>(parameters => parameters.Add(component => component.Graph, graph));
        cut.Find("select").Change("Ready");
        cut.WaitForAssertion(() =>
        {
            var definition = (string)JSInterop.Invocations["mermaidHelper.registerNative"].Last().Arguments[1]!;
            Assert.Contains("Ready work", definition);
            Assert.Contains("Completed prerequisite", definition);
            Assert.DoesNotContain("Blocked work", definition);
            Assert.Contains("Ready work", cut.Find("svg").TextContent);
            Assert.Contains("Completed prerequisite", cut.Find("svg").TextContent);
            Assert.DoesNotContain("Blocked work", cut.Find("svg").TextContent);
            Assert.DoesNotContain("Blocked work", cut.Find("tbody").TextContent);
        });
    }

    [Fact]
    public void TaskGroupingLabelsBugParentsCorrectly()
    {
        var task = new ProductBacklogItem
        { PbiId = 2, ProjectId = 42, Type = PbiType.Task, ProjectNumber = 1, ParentStoryId = 5, Title = "Repair" };
        var graph = new DependencyGraphDto(42, 10, 1,
            [new(task, "Ready", false, true, false, false, [], [], 3, null, PbiType.Bug)], [], "", []);
        using var cut = Render<SprintDependencyView>(parameters => parameters.Add(component => component.Graph, graph));
        Assert.Contains("Tasks for bug #3", cut.Find("svg").TextContent);
        Assert.Contains("Bug #3", cut.Find("tbody").TextContent);
        Assert.Contains("Tasks for bug #3", DependencyGraphMermaid.Write(graph.Nodes, graph.Edges, graph.Revision));
    }

    [Fact]
    public void SvgDiagramShowsPrerequisiteDirectionAndUnresolvedItems()
    {
        var dependent = new ProductBacklogItem { PbiId = 2, ProjectId = 42, ProjectNumber = 22, Title = "Dependent <work>" };
        var prerequisite = new ProductBacklogItem { PbiId = 1, ProjectId = 42, ProjectNumber = 11, Title = "Prerequisite" };
        var graph = new DependencyGraphDto(42, 10, 1,
            [new(dependent, "Blocked", false, false, false, false, [1, 3], []),
             new(prerequisite, "Ready", false, true, false, false, [], [])],
            [new(2, 1), new(2, 3)], "", []);

        using var cut = Render<SprintDependencyView>(parameters => parameters.Add(component => component.Graph, graph));
        var svg = cut.Find("svg");
        Assert.NotNull(svg.QuerySelector("path[aria-label='Story #11 Prerequisite is a prerequisite of Story #22 Dependent <work>']"));
        Assert.NotNull(svg.QuerySelector("path[aria-label='Unresolved prerequisite is a prerequisite of Story #22 Dependent <work>']"));
        Assert.NotNull(svg.QuerySelector("g[aria-label='Unresolved prerequisite']"));
        Assert.Contains("Dependent &lt;work&gt;", cut.Markup);
        Assert.NotNull(svg.QuerySelector("g[role='button'][aria-label='Story #11 Prerequisite, Ready']"));
    }

    private static List<ProductBacklogItem> SampleItems() =>
    [
        new()
        {
            PbiId = 1,
            ProjectId = 42,
            Title = "Foundation",
            Status = PbiStatus.Done,
            Priority = PbiPriority.Medium,
            StoryPoints = PbiPoints.Three,
            DateCreated = DateTime.UtcNow,
            LastUpdated = DateTime.UtcNow
        },
        new()
        {
            PbiId = 2,
            ProjectId = 42,
            Title = "Dependent work",
            Status = PbiStatus.InProgress,
            Priority = PbiPriority.High,
            StoryPoints = PbiPoints.Five,
            DependsOnPbiId = 1,
            IsFlagged = true,
            DateCreated = DateTime.UtcNow,
            LastUpdated = DateTime.UtcNow
        }
    ];
}








