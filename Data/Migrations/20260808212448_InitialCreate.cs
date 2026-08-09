using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Stock.Data.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PredictionHistories",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    CompanySymbol = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    RequestedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    LastClose = table.Column<decimal>(type: "decimal(18,2)", nullable: true),
                    LastCloseDate = table.Column<DateTime>(type: "datetime2", nullable: true),
                    PrimaryModelUsed = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    PrimaryPredictedClose = table.Column<decimal>(type: "decimal(18,2)", nullable: true),
                    PrimaryPredictedDate = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PredictionHistories", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PredictionModelResults",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    PredictionHistoryId = table.Column<int>(type: "int", nullable: false),
                    ModelName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Error = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PredictionModelResults", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PredictionModelResults_PredictionHistories_PredictionHistoryId",
                        column: x => x.PredictionHistoryId,
                        principalTable: "PredictionHistories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PredictionForecastDays",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    PredictionModelResultId = table.Column<int>(type: "int", nullable: false),
                    ForecastDate = table.Column<DateTime>(type: "datetime2", nullable: false),
                    PredictedClose = table.Column<decimal>(type: "decimal(18,2)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PredictionForecastDays", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PredictionForecastDays_PredictionModelResults_PredictionModelResultId",
                        column: x => x.PredictionModelResultId,
                        principalTable: "PredictionModelResults",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PredictionForecastDays_PredictionModelResultId",
                table: "PredictionForecastDays",
                column: "PredictionModelResultId");

            migrationBuilder.CreateIndex(
                name: "IX_PredictionHistories_CompanySymbol_RequestedAtUtc",
                table: "PredictionHistories",
                columns: new[] { "CompanySymbol", "RequestedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_PredictionModelResults_PredictionHistoryId",
                table: "PredictionModelResults",
                column: "PredictionHistoryId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PredictionForecastDays");

            migrationBuilder.DropTable(
                name: "PredictionModelResults");

            migrationBuilder.DropTable(
                name: "PredictionHistories");
        }
    }
}
