using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CSVC.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ServiceOrderDrafts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_service_orders_status",
                table: "service_orders");

            migrationBuilder.AddColumn<bool>(
                name: "is_private",
                table: "service_orders",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddCheckConstraint(
                name: "ck_service_orders_status",
                table: "service_orders",
                sql: "status IN ('Created','PendingApproval','InProgress','Completed','Canceled')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_service_orders_visibility",
                table: "service_orders",
                sql: "CASE WHEN status = 'Canceled' THEN TRUE ELSE is_private = (status = 'Created') END");

            SetSourceWriteGuard(migrationBuilder, allowDrafts: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM service_orders WHERE is_private) THEN
                        RAISE EXCEPTION 'Cannot roll back service order drafts while private orders exist';
                    END IF;
                END $$;
                """);
            SetSourceWriteGuard(migrationBuilder, allowDrafts: false);

            migrationBuilder.DropCheckConstraint(
                name: "ck_service_orders_status",
                table: "service_orders");

            migrationBuilder.DropCheckConstraint(
                name: "ck_service_orders_visibility",
                table: "service_orders");

            migrationBuilder.DropColumn(
                name: "is_private",
                table: "service_orders");

            migrationBuilder.AddCheckConstraint(
                name: "ck_service_orders_status",
                table: "service_orders",
                sql: "status IN ('PendingApproval','InProgress','Completed','Canceled')");
        }

        internal static void SetSourceWriteGuard(MigrationBuilder migrationBuilder, bool allowDrafts, bool allowRevision = false)
        {
            var notesLocked = allowDrafts
                ? "OLD.status NOT IN ('Created','PendingApproval')"
                : "OLD.status<>'PendingApproval'";
            var draftTransition = allowDrafts
                ? "(OLD.status='Created' AND NEW.status IN ('PendingApproval','Canceled')) OR "
                : "";
            var revisionTransition = allowRevision
                ? "(OLD.status='PendingApproval' AND NEW.status='Created' AND OLD.source_request_id IS NULL AND NEW.is_private) OR "
                : "";
            migrationBuilder.Sql($"""
                CREATE OR REPLACE FUNCTION v9_source_write_guard() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                  IF TG_TABLE_NAME='service_orders' THEN
                    IF (NEW.id,NEW.order_type,NEW.create_request_id,NEW.create_request_hash,NEW.created_by_account_id,NEW.created_at,NEW.display_code)
                      IS DISTINCT FROM (OLD.id,OLD.order_type,OLD.create_request_id,OLD.create_request_hash,OLD.created_by_account_id,OLD.created_at,OLD.display_code)
                      OR ({notesLocked} AND NEW.notes IS DISTINCT FROM OLD.notes) THEN
                      RAISE EXCEPTION 'Approved source configuration is immutable' USING ERRCODE='23514',CONSTRAINT='ck_v9_source_configuration';
                    END IF;
                    IF OLD.status<>NEW.status AND NOT ({draftTransition}{revisionTransition}(OLD.status='PendingApproval' AND NEW.status IN ('InProgress','Canceled'))
                      OR (OLD.status='InProgress' AND NEW.status='Completed')) THEN
                      RAISE EXCEPTION 'Invalid source transition' USING ERRCODE='23514',CONSTRAINT='ck_v9_source_transition';
                    END IF;
                  ELSE
                    IF OLD.execution_status IS NOT NULL AND (NEW.service_order_id,NEW.device_id,NEW.item_no,NEW.execution_method,NEW.work_description,NEW.notes,
                        NEW.device_code_snapshot,NEW.device_name_snapshot,NEW.serial_snapshot)
                      IS DISTINCT FROM (OLD.service_order_id,OLD.device_id,OLD.item_no,OLD.execution_method,OLD.work_description,OLD.notes,
                        OLD.device_code_snapshot,OLD.device_name_snapshot,OLD.serial_snapshot) THEN
                      RAISE EXCEPTION 'Approved source items are immutable' USING ERRCODE='23514',CONSTRAINT='ck_v9_source_configuration';
                    END IF;
                    IF OLD.execution_status IN ('Completed','Failed','NotExecuted') AND
                      (NEW.execution_status,NEW.result_description,NEW.result_recorded_by_account_id,NEW.result_recorded_at,NEW.result_request_id)
                      IS DISTINCT FROM (OLD.execution_status,OLD.result_description,OLD.result_recorded_by_account_id,OLD.result_recorded_at,OLD.result_request_id) THEN
                      RAISE EXCEPTION 'Professional result is final' USING ERRCODE='23514',CONSTRAINT='ck_v9_source_result';
                    END IF;
                  END IF;
                  RETURN NEW;
                END $$;
                """);
        }
    }
}
