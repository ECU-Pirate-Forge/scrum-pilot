using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ScrumPilot.Data.Migrations.Organization
{
    /// <inheritdoc />
    public partial class AddProjectWorkNumbers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ProjectNumber",
                table: "Stories",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "ProjectNumber",
                table: "ProblemStatements",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "NumberKind",
                table: "Stories",
                type: "int",
                nullable: false,
                computedColumnSql: "CASE WHEN [Type] = 'Task' THEN 1 ELSE 0 END",
                stored: true);

            migrationBuilder.CreateTable(
                name: "ProjectWorkNumberCounter",
                columns: table => new
                {
                    ProjectId = table.Column<int>(type: "int", nullable: false),
                    StoryNumber = table.Column<int>(type: "int", nullable: false),
                    TaskNumber = table.Column<int>(type: "int", nullable: false),
                    ProblemNumber = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProjectWorkNumberCounter", x => x.ProjectId);
                    table.ForeignKey(
                        name: "FK_ProjectWorkNumberCounter_Project_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "Project",
                        principalColumn: "ProjectId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.Sql("""
                WITH numbered AS (
                    SELECT [ProjectNumber], ROW_NUMBER() OVER
                        (PARTITION BY [ProjectId], [NumberKind] ORDER BY [PbiId]) AS [Number]
                    FROM [Stories]
                )
                UPDATE numbered SET [ProjectNumber] = CONVERT(int, [Number]);

                WITH numbered AS (
                    SELECT [ProjectNumber], ROW_NUMBER() OVER
                        (PARTITION BY [ProjectId] ORDER BY [ProblemStatementId]) AS [Number]
                    FROM [ProblemStatements]
                )
                UPDATE numbered SET [ProjectNumber] = CONVERT(int, [Number]);

                INSERT INTO [ProjectWorkNumberCounter] ([ProjectId], [StoryNumber], [TaskNumber], [ProblemNumber])
                SELECT p.[ProjectId],
                    COALESCE((SELECT MAX(s.[ProjectNumber]) FROM [Stories] s
                        WHERE s.[ProjectId] = p.[ProjectId] AND s.[NumberKind] = 0), 0),
                    COALESCE((SELECT MAX(s.[ProjectNumber]) FROM [Stories] s
                        WHERE s.[ProjectId] = p.[ProjectId] AND s.[NumberKind] = 1), 0),
                    COALESCE((SELECT MAX(q.[ProjectNumber]) FROM [ProblemStatements] q
                        WHERE q.[ProjectId] = p.[ProjectId]), 0)
                FROM [Project] p;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_Stories_ProjectId_NumberKind_ProjectNumber",
                table: "Stories",
                columns: new[] { "ProjectId", "NumberKind", "ProjectNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProblemStatements_ProjectId_ProjectNumber",
                table: "ProblemStatements",
                columns: new[] { "ProjectId", "ProjectNumber" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProjectWorkNumberCounter");

            migrationBuilder.DropIndex(
                name: "IX_Stories_ProjectId_NumberKind_ProjectNumber",
                table: "Stories");

            migrationBuilder.DropIndex(
                name: "IX_ProblemStatements_ProjectId_ProjectNumber",
                table: "ProblemStatements");

            migrationBuilder.DropColumn(
                name: "NumberKind",
                table: "Stories");

            migrationBuilder.DropColumn(
                name: "ProjectNumber",
                table: "Stories");

            migrationBuilder.DropColumn(
                name: "ProjectNumber",
                table: "ProblemStatements");
        }
    }
}
