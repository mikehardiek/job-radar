using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JobRadar.Data.Migrations
{
    /// <summary>
    /// The backup export reads every table in one SNAPSHOT transaction (one consistent moment, no locks), so marks and decisions
    /// written while it runs neither wait for it nor deadlock with it. READ_COMMITTED_SNAPSHOT (an earlier migration) covers plain
    /// reads only; a SNAPSHOT transaction needs ALLOW_SNAPSHOT_ISOLATION. ALTER DATABASE cannot run inside a transaction.
    /// </summary>
    public partial class Phase4aSnapshotIsolation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON", suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION OFF", suppressTransaction: true);
        }
    }
}
