using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ScrumPilot.Data.Migrations.Organization
{
    /// <inheritdoc />
    public partial class AddDependencySuggestions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DependencySuggestionRuns",
                columns: table => new
                {
                    DependencySuggestionRunId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ProjectId = table.Column<int>(type: "int", nullable: false),
                    SprintId = table.Column<int>(type: "int", nullable: true),
                    SourcePbiId = table.Column<int>(type: "int", nullable: true),
                    GraphRevision = table.Column<long>(type: "bigint", nullable: false),
                    ActorId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
                    MembershipInstanceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StorageKey = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    OperationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    State = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Error = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DependencySuggestionRuns", x => x.DependencySuggestionRunId);
                    table.UniqueConstraint("AK_DependencySuggestionRuns_ProjectId_DependencySuggestionRunId", x => new { x.ProjectId, x.DependencySuggestionRunId });
                    table.ForeignKey(
                        name: "FK_DependencySuggestionRuns_Project_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "Project",
                        principalColumn: "ProjectId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DependencySuggestions",
                columns: table => new
                {
                    DependencySuggestionId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ProjectId = table.Column<int>(type: "int", nullable: false),
                    DependencySuggestionRunId = table.Column<int>(type: "int", nullable: false),
                    DependentPbiId = table.Column<int>(type: "int", nullable: false),
                    PrerequisitePbiId = table.Column<int>(type: "int", nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    Decision = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DependencySuggestions", x => x.DependencySuggestionId);
                    table.UniqueConstraint("AK_DependencySuggestions_ProjectId_DependencySuggestionId", x => new { x.ProjectId, x.DependencySuggestionId });
                    table.ForeignKey(
                        name: "FK_DependencySuggestions_DependencySuggestionRuns_ProjectId_DependencySuggestionRunId",
                        columns: x => new { x.ProjectId, x.DependencySuggestionRunId },
                        principalTable: "DependencySuggestionRuns",
                        principalColumns: new[] { "ProjectId", "DependencySuggestionRunId" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_DependencySuggestions_Project_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "Project",
                        principalColumn: "ProjectId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DependencySuggestionRuns_ProjectId_State",
                table: "DependencySuggestionRuns",
                columns: new[] { "ProjectId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_DependencySuggestions_DependencySuggestionRunId_DependentPbiId_PrerequisitePbiId",
                table: "DependencySuggestions",
                columns: new[] { "DependencySuggestionRunId", "DependentPbiId", "PrerequisitePbiId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DependencySuggestions_ProjectId_DependencySuggestionRunId",
                table: "DependencySuggestions",
                columns: new[] { "ProjectId", "DependencySuggestionRunId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DependencySuggestions");

            migrationBuilder.DropTable(
                name: "DependencySuggestionRuns");
        }
    }
}
