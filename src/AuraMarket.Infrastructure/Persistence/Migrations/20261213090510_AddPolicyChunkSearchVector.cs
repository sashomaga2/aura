using Microsoft.EntityFrameworkCore.Migrations;
using NpgsqlTypes;

#nullable disable

namespace AuraMarket.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPolicyChunkSearchVector : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<NpgsqlTsVector>(
                name: "search_vector",
                table: "policy_chunks",
                type: "tsvector",
                nullable: true,
                computedColumnSql: "to_tsvector('english', content)",
                stored: true);

            migrationBuilder.CreateIndex(
                name: "ix_policy_chunks_search_vector",
                table: "policy_chunks",
                column: "search_vector")
                .Annotation("Npgsql:IndexMethod", "GIN");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_policy_chunks_search_vector",
                table: "policy_chunks");

            migrationBuilder.DropColumn(
                name: "search_vector",
                table: "policy_chunks");
        }
    }
}
