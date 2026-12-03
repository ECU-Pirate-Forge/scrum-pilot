using System.Net;
using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using NSubstitute;
using ScrumPilot.FluentWeb.Components.Organizations;
using ScrumPilot.FluentWeb.Components.ProjectManagement;
using ScrumPilot.FluentWeb.Pages;
using ScrumPilot.FluentWeb.Services;
using ScrumPilot.FluentWeb.Tests.TestHelpers;
using ScrumPilot.Shared.Models;
using Xunit;

namespace ScrumPilot.FluentWeb.Tests.Management;

public class ManagementPageTests : FluentFrontendTestBase
{
    private readonly ProjectStateService _projectState;
    private readonly OrganizationStateService _organizationState;
    private readonly IAppDialogService _dialogs;
    private bool _nextConfirmation;
    private bool _lastDestructive;

    public ManagementPageTests() : base(Substitute.For<IAppDialogService>())
    {
        _dialogs = Services.GetRequiredService<IAppDialogService>();
        _projectState = Services.GetRequiredService<ProjectStateService>();
        _organizationState = Services.GetRequiredService<OrganizationStateService>();
    }

    [Fact]
    public void Project_management_loads_and_renders_project_list()
    {
        SelectOrganization();
        RegisterProjectManagementRoutes([Project(10, "Apollo", "Migration work")]);
        _projectState.SetProject(Project(10, "Apollo", "Migration work"));

        using var cut = Render<ProjectManagement>();

        cut.WaitForAssertion(() => Assert.Contains("Apollo", cut.Markup));
        Assert.Contains("Migration work", cut.Markup);
        Assert.DoesNotContain("mud-", cut.Markup, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Member_can_add_and_edit_sprints()
    {
        var sprint = new Sprint
        {
            SprintId = 3,
            ProjectId = 44,
            SprintTitle = "Sprint 3",
            SprintGoal = "Improve delivery",
            IsOpen = true,
        };
        var created = (Sprint?)null;
        using var cut = Render<SprintManagementPanel>(parameters => parameters
            .Add(p => p.Sprints, new[] { sprint })
            .Add(p => p.CanManageSprints, true)
            .Add(p => p.OnCreate, EventCallback.Factory.Create<Sprint>(this, value => created = value)));

        Assert.Contains("Add sprint", cut.Markup);
        Assert.Contains("Edit", cut.Markup);

        cut.FindAll("fluent-button").First(button => button.TextContent.Contains("Add sprint", StringComparison.OrdinalIgnoreCase)).Click();
        cut.FindAll("fluent-text-input")[0].Change("Sprint 4");
        cut.FindAll("fluent-textarea")[0].Change("Prepare release");
        cut.FindAll("fluent-button").First(button => button.TextContent.Contains("Save sprint", StringComparison.OrdinalIgnoreCase)).Click();

        Assert.NotNull(created);
        Assert.Equal("Sprint 4", created.SprintTitle);
    }

    [Fact]
    public void Creating_project_posts_expected_payload_and_notifies_project_list_changed()
    {
        SelectOrganization();
        RegisterProjectManagementRoutes([]);
        Http.On(HttpMethod.Post, "api/organizations/7/projects", (_, body) =>
            MockHttpHandler.Json(Project(44, "Roadmap", "Quarterly plan"), HttpStatusCode.OK));
        var notified = false;
        int? projectWhenNotified = null;
        _projectState.OnProjectListChanged += () =>
        {
            notified = true;
            projectWhenNotified = _projectState.SelectedProjectId;
        };

        using var cut = Render<ProjectManagement>();
        cut.WaitForAssertion(() => Assert.Contains("No projects yet", cut.Markup));

        cut.FindAll("fluent-button").First(button => button.TextContent.Contains("Add", StringComparison.OrdinalIgnoreCase)).Click();
        var inputs = cut.FindAll("fluent-text-input");
        inputs[0].Change("Roadmap");
        cut.Find("fluent-textarea").Change("Quarterly plan");
        cut.FindAll("fluent-button").First(button => button.TextContent.Contains("Save", StringComparison.OrdinalIgnoreCase)).Click();

        cut.WaitForAssertion(() =>
        {
            var request = Assert.Single(Http.RequestsTo(HttpMethod.Post, "api/organizations/7/projects"));
            using var document = JsonDocument.Parse(request.Body!);
            Assert.Equal("Roadmap", document.RootElement.GetProperty("projectName").GetString());
            Assert.Equal("Quarterly plan", document.RootElement.GetProperty("description").GetString());
            Assert.True(notified);
            Assert.Equal(44, projectWhenNotified);
        });
    }

    [Fact]
    public void Organization_members_render_loaded_members()
    {
        Http.OnGetJson("api/organizations/7/members", new List<OrganizationMemberDto>
        {
            new(7, "owner-id", OrganizationRole.Owner, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), "owner@example.test"),
            new(7, "member-id", OrganizationRole.Member, new DateTime(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc), "member@example.test"),
        });
        Http.OnGetJson("api/organizations/7/invitations", new List<OrganizationInvitationDto>());

        using var cut = Render<OrganizationMembers>(parameters => parameters
            .Add(p => p.OrganizationId, 7)
            .Add(p => p.CanManage, true));

        cut.WaitForAssertion(() => Assert.Contains("member@example.test", cut.Markup));
        Assert.Contains("owner@example.test", cut.Markup);
        Assert.DoesNotContain("member-id", cut.Markup);
        Assert.Contains("Promote", cut.Markup);
    }

    [Fact]
    public void Organization_management_groups_members_and_project_access_in_tabs()
    {
        var organization = new OrganizationSummaryDto(7, "Acme", OrganizationRole.Owner, false);
        SelectOrganization();
        Http.OnGetJson("api/organizations", new[] { organization });
        Http.OnGetJson("api/organizations/7/projects", new[] { Project(44, "Apollo") });
        Http.OnGetJson("api/organizations/deleted", Array.Empty<OrganizationSummaryDto>());
        Http.OnGetJson("api/organizations/7/members", Array.Empty<OrganizationMemberDto>());
        Http.OnGetJson("api/organizations/7/invitations", Array.Empty<OrganizationInvitationDto>());
        Http.OnGetJson("api/organizations/7/projects/44/members", Array.Empty<ProjectMemberAccessDto>());

        using var cut = Render<OrganizationManagement>(parameters =>
            parameters.Add(page => page.OrganizationId, 7));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Members", cut.Markup);
            Assert.Contains("Project access", cut.Markup);
            Assert.Contains("Apollo", cut.Markup);
            Assert.Contains("Danger zone", cut.Markup);
        });
    }

    [Fact]
    public void Owner_can_grant_project_access_to_a_named_member_without_access()
    {
        SelectOrganization();
        const string path = "api/organizations/7/projects/44/members";
        var member = new ProjectMemberAccessDto("member-id", OrganizationRole.Member, false, "member@example.test");
        Http.OnGetJson(path, new[] { member });
        Http.On(HttpMethod.Put, $"{path}/member-id", (_, _) =>
        {
            Http.OnGetJson(path, new[] { member with { HasExplicitAccess = true } });
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });

        using var cut = Render<ProjectAccessEditor>(parameters => parameters
            .Add(p => p.ProjectId, 44)
            .Add(p => p.CanManage, true));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("member@example.test", cut.Markup);
            Assert.Contains("No access", cut.Markup);
        });
        cut.Find("fluent-button[data-user='member-id']").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.Single(Http.RequestsTo(HttpMethod.Put, $"{path}/member-id"));
            Assert.Contains("Access granted", cut.Markup);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pending_invitation_can_be_copied_with_manual_fallback(bool clipboardBlocked)
    {
        const string url = "https://app.example.test/fluentweb/accept-invitation?token=test-token";
        const string path = "api/organizations/7/invitations";
        var invitation = new OrganizationInvitationDto(11, 7, "member@example.test", "owner",
            OrganizationRole.Member, OrganizationInvitationStatus.Pending, DateTime.UnixEpoch,
            DateTime.UnixEpoch.AddDays(3), null, null, null);
        Http.OnGetJson("api/organizations/7/members", Array.Empty<OrganizationMemberDto>());
        Http.OnGetJson(path, new[] { invitation });
        Http.On(HttpMethod.Post, $"{path}/11/share-link", (_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = System.Net.Http.Json.JsonContent.Create(
                new OrganizationInvitationLinkResponse(invitation with { OrganizationInvitationId = 12 }, url))
        });
        _dialogs.ConfirmAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>())
            .Returns(true);
        var clipboard = JSInterop.SetupVoid("navigator.clipboard.writeText", url);
        if (clipboardBlocked) clipboard.SetException(new JSException("Clipboard blocked"));
        else clipboard.SetVoidResult();

        using var cut = Render<OrganizationMembers>(parameters => parameters
            .Add(p => p.OrganizationId, 7)
            .Add(p => p.CanManage, true));

        cut.WaitForElement("fluent-button[data-action='copy-invite-link']").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.Single(Http.RequestsTo(HttpMethod.Post, $"{path}/11/share-link"));
            Assert.Single(clipboard.Invocations);
            if (clipboardBlocked)
            {
                Assert.Contains("Clipboard access was unavailable.", cut.Markup);
                Assert.Equal(url, cut.Find("input[readonly]").GetAttribute("value"));
            }
            else
            {
                Notifications.Received(1).ShowSuccess("Invitation link copied.");
                Assert.DoesNotContain(url, cut.Markup);
            }
        });
    }

    [Fact]
    public void CSV_invitation_input_sends_one_request_per_unique_email()
    {
        const string path = "api/organizations/7/invitations";
        var invitedEmails = new List<string>();
        Http.OnGetJson("api/organizations/7/members", Array.Empty<OrganizationMemberDto>());
        Http.OnGetJson(path, Array.Empty<OrganizationInvitationDto>());
        Http.On(HttpMethod.Post, path, (_, body) =>
        {
            using var document = JsonDocument.Parse(body!);
            invitedEmails.Add(document.RootElement.GetProperty("email").GetString()!);
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = System.Net.Http.Json.JsonContent.Create(
                    new OrganizationInvitationDto(
                        invitedEmails.Count,
                        7,
                        invitedEmails[^1],
                        "owner",
                        OrganizationRole.Member,
                        OrganizationInvitationStatus.Pending,
                        DateTime.UnixEpoch,
                        DateTime.UnixEpoch.AddDays(3),
                        null,
                        null,
                        null))
            };
        });

        using var cut = Render<OrganizationMembers>(parameters => parameters
            .Add(p => p.OrganizationId, 7)
            .Add(p => p.CanManage, true));

        cut.Find("fluent-text-input").Change(
            "first@example.com, SECOND@example.com; first@example.com\nthird@example.com");
        cut.Find("fluent-button[data-action='invite']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(
                ["first@example.com", "SECOND@example.com", "third@example.com"],
                invitedEmails);
            Assert.Contains("Invite email(s)", cut.Markup);
        });
    }

    [Fact]
    public void Failed_email_delivery_refreshes_pending_invitations_for_manual_sharing()
    {
        const string path = "api/organizations/7/invitations";
        var invitation = new OrganizationInvitationDto(11, 7, "member@example.test", "owner",
            OrganizationRole.Member, OrganizationInvitationStatus.Pending, DateTime.UnixEpoch,
            DateTime.UnixEpoch.AddDays(3), null, null, "Delivery failed.");
        Http.OnGetJson("api/organizations/7/members", Array.Empty<OrganizationMemberDto>());
        Http.OnGetJson(path, Array.Empty<OrganizationInvitationDto>());
        Http.On(HttpMethod.Post, path, (_, _) =>
        {
            Http.OnGetJson(path, new[] { invitation });
            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        });

        using var cut = Render<OrganizationMembers>(parameters => parameters
            .Add(p => p.OrganizationId, 7)
            .Add(p => p.CanManage, true));

        cut.Find("fluent-text-input").Change("member@example.test");
        cut.Find("fluent-button[data-action='invite']").Click();
        cut.WaitForAssertion(() =>
        {
            Notifications.Received(1).ShowError("Unable to send invitation.");
            Assert.Single(cut.FindAll("fluent-button[data-action='copy-invite-link']"));
        });
    }

    [Fact]
    public void Delete_organization_requires_confirmation_before_request()
    {
        var organization = new OrganizationSummaryDto(7, "Acme", OrganizationRole.Owner, false);
        Http.OnStatus(HttpMethod.Delete, "api/organizations/7", HttpStatusCode.NoContent);

        _nextConfirmation = false;
        using var declined = Render<OrganizationDangerZone>(parameters => parameters
            .Add(p => p.Organization, organization)
            .Add(p => p.ConfirmAsync, ConfirmAsync));
        Assert.Equal(2, declined.FindAll(".danger-zone-actions .danger-action").Count);
        declined.Find("fluent-button[data-action='delete']").Click();
        Assert.Empty(Http.RequestsTo(HttpMethod.Delete, "api/organizations/7"));
        Assert.True(_lastDestructive);

        _nextConfirmation = true;
        using var accepted = Render<OrganizationDangerZone>(parameters => parameters
            .Add(p => p.Organization, organization)
            .Add(p => p.ConfirmAsync, ConfirmAsync));
        accepted.Find("fluent-button[data-action='delete']").Click();
        accepted.WaitForAssertion(() => Assert.Single(Http.RequestsTo(HttpMethod.Delete, "api/organizations/7")));
    }

    private void SelectOrganization() =>
        _organizationState.SetOrganization(new OrganizationSummaryDto(7, "Acme", OrganizationRole.Owner, false));

    private void RegisterProjectManagementRoutes(List<Project> projects)
    {
        Http.OnGetJson("api/organizations/7/projects", projects);
        Http.OnGetJson("api/sprint", new List<Sprint>());
        Http.OnGetJson("api/epic", new List<Epic>());
        Http.OnGetJson("api/pbi/getnondraftpbis", new List<ProductBacklogItem>());
    }

    private static Project Project(int id, string name, string? description = null) => new()
    {
        ProjectId = id,
        OrganizationId = 7,
        ProjectName = name,
        Description = description,
    };

    private Task<bool> ConfirmAsync(string title, string message, string confirmLabel, string cancelLabel, bool destructive)
    {
        _lastDestructive = destructive;
        return Task.FromResult(_nextConfirmation);
    }
}
