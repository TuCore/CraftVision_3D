using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CraftVision.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class SpreadOctoberSeventhOrders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
                -- Spread orders clustered on 2026-10-07 (UTC+7) to 1 order/day across 2026-10-07..2026-10-31,
                -- excluding 2026-10-11 (existing manual batch) and 2026-10-20 (already has 5 orders).
                DROP TABLE IF EXISTS temp_oct_order_plan;

                CREATE TEMP TABLE temp_oct_order_plan ON COMMIT DROP AS
                WITH oct_days AS (
                    SELECT
                        d::date AS day_vn,
                        ROW_NUMBER() OVER (ORDER BY d)::int AS day_idx,
                        COUNT(*) OVER ()::int AS day_cnt
                    FROM generate_series('2026-10-07'::date, '2026-10-31'::date, interval '1 day') AS d
                    WHERE d::date NOT IN ('2026-10-11'::date, '2026-10-20'::date)
                ),
                ranked AS (
                    SELECT
                        o.id AS order_id,
                        o.created_at AS old_created_at,
                        o.paid_at AS old_paid_at,
                        o.refunded_at AS old_refunded_at,
                        ROW_NUMBER() OVER (ORDER BY o.created_at ASC, o.id ASC)::int AS rn,
                        COUNT(*) OVER ()::int AS total_cnt
                    FROM orders o
                    WHERE o.is_archived = false
                      AND (o.created_at AT TIME ZONE 'Asia/Ho_Chi_Minh')::date = '2026-10-07'::date
                ),
                mapped AS (
                    SELECT
                        r.*,
                        od.day_vn AS target_date_vn,
                        (ARRAY[
                            '09:20:00', '13:45:00', '15:10:00', '11:30:00',
                            '17:05:00', '19:25:00', '14:40:00', '10:15:00',
                            '16:20:00', '18:50:00', '12:10:00', '20:05:00'
                        ])[((r.rn - 1) % 12) + 1] AS slot_time_vn,
                        ((r.rn - 1) / od.day_cnt) * 37 AS minute_bump
                    FROM ranked r
                    JOIN oct_days od
                      ON od.day_idx = 1 + CASE
                          WHEN LEAST(r.total_cnt, od.day_cnt) <= 1 THEN 0
                          ELSE ROUND(((r.rn - 1) % od.day_cnt) * (od.day_cnt - 1.0) / (LEAST(r.total_cnt, od.day_cnt) - 1))::int
                      END
                ),
                computed_created AS (
                    SELECT
                        m.*,
                        ((m.target_date_vn::text || ' ' || m.slot_time_vn || '+07')::timestamptz) + make_interval(mins => m.minute_bump) AS new_created_at
                    FROM mapped m
                ),
                computed_paid AS (
                    SELECT
                        c.*,
                        CASE
                            WHEN c.old_paid_at IS NOT NULL THEN
                                GREATEST(
                                    c.new_created_at,
                                    LEAST(
                                        ((c.target_date_vn::text || ' 23:50:00+07')::timestamptz),
                                        c.new_created_at + LEAST(GREATEST(c.old_paid_at - c.old_created_at, interval '0 minutes'), interval '2 hours')
                                    )
                                )
                            ELSE NULL
                        END AS new_paid_at
                    FROM computed_created c
                ),
                computed_all AS (
                    SELECT
                        p.*,
                        CASE
                            WHEN p.old_refunded_at IS NOT NULL THEN
                                GREATEST(
                                    COALESCE(p.new_paid_at, p.new_created_at),
                                    LEAST(
                                        ((p.target_date_vn::text || ' 23:55:00+07')::timestamptz),
                                        COALESCE(p.new_paid_at, p.new_created_at) + LEAST(GREATEST(p.old_refunded_at - COALESCE(p.old_paid_at, p.old_created_at), interval '10 minutes'), interval '1 hour')
                                    )
                                )
                            ELSE NULL
                        END AS new_refunded_at
                    FROM computed_paid p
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
                FROM computed_all;

                UPDATE orders o
                SET created_at  = p.new_created_at,
                    paid_at     = p.new_paid_at,
                    refunded_at = p.new_refunded_at,
                    updated_at  = p.new_updated_at
                FROM temp_oct_order_plan p
                WHERE o.id = p.order_id;

                UPDATE order_items oi
                SET created_at = p.new_created_at
                FROM temp_oct_order_plan p
                WHERE oi.order_id = p.order_id;

                UPDATE order_financial_events e
                SET occurred_at = CASE
                    WHEN e.kind = 'Receipt' THEN COALESCE(p.new_paid_at, CASE WHEN e.occurred_at IS NOT NULL THEN p.new_created_at ELSE NULL END)
                    WHEN e.kind = 'Refund'  THEN COALESCE(p.new_refunded_at, e.occurred_at)
                    ELSE e.occurred_at
                END
                FROM temp_oct_order_plan p
                WHERE e.order_id = p.order_id;

                UPDATE voucher_usages vu
                SET reserved_at = p.new_created_at,
                    expires_at  = CASE WHEN vu.expires_at  IS NOT NULL THEN p.new_created_at + interval '30 minutes' ELSE NULL END,
                    used_at     = CASE WHEN vu.used_at     IS NOT NULL THEN COALESCE(p.new_paid_at, p.new_created_at + interval '5 minutes') ELSE NULL END,
                    released_at = CASE WHEN vu.released_at IS NOT NULL THEN p.new_created_at + interval '30 minutes' ELSE NULL END
                FROM temp_oct_order_plan p
                WHERE vu.order_id = p.order_id;

                UPDATE gifts g
                SET created_at = p.new_created_at,
                    updated_at = p.new_updated_at
                FROM order_items oi
                JOIN temp_oct_order_plan p ON p.order_id = oi.order_id
                WHERE g.order_item_id = oi.id;

                UPDATE gift_ai_profiles gap
                SET created_at = p.new_created_at
                FROM gifts g
                JOIN order_items oi ON oi.id = g.order_item_id
                JOIN temp_oct_order_plan p ON p.order_id = oi.order_id
                WHERE gap.gift_id = g.id;

                UPDATE gift_media gm
                SET created_at = p.new_created_at
                FROM gifts g
                JOIN order_items oi ON oi.id = g.order_item_id
                JOIN temp_oct_order_plan p ON p.order_id = oi.order_id
                WHERE gm.gift_id = g.id;

                DROP TABLE IF EXISTS temp_oct_order_plan;
            ");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Intentional no-op: original clustered 2026-10-07 timestamps are not reconstructed automatically.
        }
    }
}
