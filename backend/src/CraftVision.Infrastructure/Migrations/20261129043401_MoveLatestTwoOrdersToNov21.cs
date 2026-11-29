using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CraftVision.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class MoveLatestTwoOrdersToNov21 : Migration
    {
        private static string BuildTimestampShiftSql(string scheduleValues) => $@"
            DROP TABLE IF EXISTS temp_nov21_order_plan;

            CREATE TEMP TABLE temp_nov21_order_plan ON COMMIT DROP AS
            WITH targets (order_code, target_created_at, max_day_at) AS (
                VALUES
                    {scheduleValues}
            ),
            computed AS (
                SELECT
                    o.id AS order_id,
                    t.target_created_at AS new_created_at,
                    CASE
                        WHEN o.paid_at IS NOT NULL THEN
                            GREATEST(
                                t.target_created_at,
                                LEAST(
                                    now() - interval '2 minutes',
                                    t.max_day_at,
                                    t.target_created_at + LEAST(GREATEST(o.paid_at - o.created_at, interval '2 minutes'), interval '2 hours')
                                )
                            )
                        ELSE NULL
                    END AS new_paid_at,
                    o.refunded_at AS old_refunded_at,
                    o.paid_at AS old_paid_at,
                    o.created_at AS old_created_at,
                    t.max_day_at
                FROM orders o
                JOIN targets t ON t.order_code = o.order_code
            ),
            final_plan AS (
                SELECT
                    order_id,
                    new_created_at,
                    new_paid_at,
                    CASE
                        WHEN old_refunded_at IS NOT NULL THEN
                            GREATEST(
                                COALESCE(new_paid_at, new_created_at),
                                LEAST(
                                    now() - interval '1 minute',
                                    max_day_at + interval '5 minutes',
                                    COALESCE(new_paid_at, new_created_at) + LEAST(GREATEST(old_refunded_at - COALESCE(old_paid_at, old_created_at), interval '10 minutes'), interval '1 hour')
                                )
                            )
                        ELSE NULL
                    END AS new_refunded_at
                FROM computed
            )
            SELECT
                order_id,
                new_created_at,
                new_paid_at,
                new_refunded_at,
                GREATEST(
                    new_created_at,
                    COALESCE(new_paid_at, new_created_at),
                    COALESCE(new_refunded_at, new_created_at)
                ) AS new_updated_at
            FROM final_plan;

            UPDATE orders o
            SET created_at  = p.new_created_at,
                paid_at     = p.new_paid_at,
                refunded_at = p.new_refunded_at,
                updated_at  = p.new_updated_at
            FROM temp_nov21_order_plan p
            WHERE o.id = p.order_id;

            UPDATE order_items oi
            SET created_at = p.new_created_at
            FROM temp_nov21_order_plan p
            WHERE oi.order_id = p.order_id;

            UPDATE order_financial_events e
            SET occurred_at = CASE
                WHEN e.kind = 'Receipt' THEN COALESCE(p.new_paid_at, CASE WHEN e.occurred_at IS NOT NULL THEN p.new_created_at ELSE NULL END)
                WHEN e.kind = 'Refund'  THEN COALESCE(p.new_refunded_at, e.occurred_at)
                ELSE e.occurred_at
            END
            FROM temp_nov21_order_plan p
            WHERE e.order_id = p.order_id;

            UPDATE voucher_usages vu
            SET reserved_at = p.new_created_at,
                expires_at  = CASE WHEN vu.expires_at  IS NOT NULL THEN p.new_created_at + interval '30 minutes' ELSE NULL END,
                used_at     = CASE WHEN vu.used_at     IS NOT NULL THEN COALESCE(p.new_paid_at, p.new_created_at + interval '5 minutes') ELSE NULL END,
                released_at = CASE WHEN vu.released_at IS NOT NULL THEN LEAST(now() - interval '1 minute', p.new_created_at + interval '30 minutes') ELSE NULL END
            FROM temp_nov21_order_plan p
            WHERE vu.order_id = p.order_id;

            UPDATE gifts g
            SET created_at = p.new_created_at,
                updated_at = p.new_updated_at
            FROM order_items oi
            JOIN temp_nov21_order_plan p ON p.order_id = oi.order_id
            WHERE g.order_item_id = oi.id;

            UPDATE gift_ai_profiles gap
            SET created_at = p.new_created_at
            FROM gifts g
            JOIN order_items oi ON oi.id = g.order_item_id
            JOIN temp_nov21_order_plan p ON p.order_id = oi.order_id
            WHERE gap.gift_id = g.id;

            UPDATE gift_media gm
            SET created_at = p.new_created_at
            FROM gifts g
            JOIN order_items oi ON oi.id = g.order_item_id
            JOIN temp_nov21_order_plan p ON p.order_id = oi.order_id
            WHERE gm.gift_id = g.id;

            DROP TABLE IF EXISTS temp_nov21_order_plan;";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(BuildTimestampShiftSql(@"
                    ('261113103926745', '2026-11-21 10:35:00+07'::timestamptz, '2026-11-21 23:50:00+07'::timestamptz),
                    ('261113152411106', '2026-11-21 16:20:00+07'::timestamptz, '2026-11-21 23:50:00+07'::timestamptz)"));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(BuildTimestampShiftSql(@"
                    ('261113103926745', '2026-11-24 16:45:00+07'::timestamptz, '2026-11-24 23:50:00+07'::timestamptz),
                    ('261113152411106', '2026-11-29 08:45:00+07'::timestamptz, '2026-11-29 23:50:00+07'::timestamptz)"));
        }
    }
}
