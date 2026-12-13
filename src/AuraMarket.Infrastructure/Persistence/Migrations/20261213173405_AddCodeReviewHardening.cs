using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AuraMarket.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCodeReviewHardening : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_policy_audit_events_policies_policy_id",
                table: "policy_audit_events");

            migrationBuilder.AddColumn<string>(
                name: "last_edited_by",
                table: "policy_versions",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "submitted_by",
                table: "policy_versions",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "lease_token",
                table: "outbox_messages",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddForeignKey(
                name: "FK_policy_audit_events_policies_policy_id",
                table: "policy_audit_events",
                column: "policy_id",
                principalTable: "policies",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.Sql(
                """
                CREATE OR REPLACE FUNCTION prevent_policy_audit_events_mutation()
                RETURNS trigger AS $$
                BEGIN
                    RAISE EXCEPTION 'policy_audit_events is append-only; % is not permitted', TG_OP
                        USING ERRCODE = 'restrict_violation';
                END;
                $$ LANGUAGE plpgsql;

                CREATE TRIGGER tr_policy_audit_events_append_only
                BEFORE UPDATE OR DELETE ON policy_audit_events
                FOR EACH ROW EXECUTE FUNCTION prevent_policy_audit_events_mutation();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DROP TRIGGER IF EXISTS tr_policy_audit_events_append_only ON policy_audit_events;
                DROP FUNCTION IF EXISTS prevent_policy_audit_events_mutation();
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_policy_audit_events_policies_policy_id",
                table: "policy_audit_events");

            migrationBuilder.DropColumn(
                name: "last_edited_by",
                table: "policy_versions");

            migrationBuilder.DropColumn(
                name: "submitted_by",
                table: "policy_versions");

            migrationBuilder.DropColumn(
                name: "lease_token",
                table: "outbox_messages");

            migrationBuilder.AddForeignKey(
                name: "FK_policy_audit_events_policies_policy_id",
                table: "policy_audit_events",
                column: "policy_id",
                principalTable: "policies",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
