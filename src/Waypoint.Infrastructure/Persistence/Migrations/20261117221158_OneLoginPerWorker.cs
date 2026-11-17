using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Waypoint.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OneLoginPerWorker : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_memberships_organization_id_worker_id",
                table: "memberships",
                columns: new[] { "organization_id", "worker_id" },
                unique: true,
                filter: "worker_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_memberships_organization_id_worker_id",
                table: "memberships");
        }
    }
}
