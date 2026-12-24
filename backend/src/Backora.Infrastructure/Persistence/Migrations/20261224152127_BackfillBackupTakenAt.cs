using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Backora.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class BackfillBackupTakenAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Copies made before the column existed: when their backup ran, so "newest" compares like with like.
            migrationBuilder.Sql("""
                UPDATE offload_runs o SET backup_taken_at = r.started_at
                FROM backup_runs r WHERE r.id = o.backup_run_id AND o.backup_taken_at IS NULL AND r.started_at IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
