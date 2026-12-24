using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Backora.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class BackupTakenAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "backup_taken_at",
                table: "offload_runs",
                type: "timestamp with time zone",
                nullable: true);

            // Backups already recovered from the share: their data is from when the backup ran, not from the upload.
            migrationBuilder.Sql("""
                UPDATE offload_runs o SET backup_taken_at = r.started_at
                FROM backup_runs r WHERE r.id = o.backup_run_id AND r.recheck_requested_at IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "backup_taken_at",
                table: "offload_runs");
        }
    }
}
