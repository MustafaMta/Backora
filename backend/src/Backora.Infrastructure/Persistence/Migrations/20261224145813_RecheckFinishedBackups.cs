using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Backora.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RecheckFinishedBackups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_backup_runs_one_active_per_job",
                table: "backup_runs");

            migrationBuilder.AddColumn<string>(
                name: "outputs",
                table: "backup_runs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "recheck_requested_at",
                table: "backup_runs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ux_backup_runs_one_active_per_job",
                table: "backup_runs",
                column: "backup_job_id",
                unique: true,
                filter: "status IN ('Pending','Starting','Running','Verifying','Cancelling') AND recheck_requested_at IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_backup_runs_one_active_per_job",
                table: "backup_runs");

            migrationBuilder.DropColumn(
                name: "outputs",
                table: "backup_runs");

            migrationBuilder.DropColumn(
                name: "recheck_requested_at",
                table: "backup_runs");

            migrationBuilder.CreateIndex(
                name: "ux_backup_runs_one_active_per_job",
                table: "backup_runs",
                column: "backup_job_id",
                unique: true,
                filter: "status IN ('Pending','Starting','Running','Verifying','Cancelling')");
        }
    }
}
