using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CraftVision.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RedistributeOrderDates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
                -- Redistribute only the timestamp columns of existing non-manual orders placed from 2026-11-07 onward (UTC+7):
                -- 5 earliest -> 2026-10-20, 3 -> 2026-11-20, and the rest 1/day evenly across 2026-11-07..2026-11-29.
                DROP TABLE IF EXISTS temp_order_date_plan;

                CREATE TEMP TABLE temp_order_date_plan ON COMMIT DROP AS
                WITH ranked AS (
                    SELECT
                        o.id AS order_id,
                        o.created_at AS old_created_at,
                        o.paid_at AS old_paid_at,
                        o.refunded_at AS old_refunded_at,
                        ROW_NUMBER() OVER (ORDER BY o.created_at ASC, o.id ASC)::int AS rn,
                        COUNT(*) OVER ()::int AS total_cnt
                    FROM orders o
                    WHERE o.is_archived = false
                      AND o.order_code NOT LIKE 'ORD-MANUAL-%'
                      AND o.created_at >= '2026-11-07 00:00:00+07'::timestamptz
                      AND o.created_at < '2026-11-29 00:00:00+07'::timestamptz
                ),
                partitioned AS (
                    SELECT
                        r.*,
                        LEAST(5, r.total_cnt) AS oct_cnt,
                        LEAST(3, GREATEST(0, r.total_cnt - LEAST(5, r.total_cnt))) AS peak_cnt,
                        GREATEST(0, r.total_cnt - LEAST(5, r.total_cnt) - LEAST(3, GREATEST(0, r.total_cnt - LEAST(5, r.total_cnt)))) AS spread_cnt
                    FROM ranked r
                ),
                buckets AS (
                    SELECT
                        p.*,
                        CASE
                            WHEN p.spread_cnt <= 0 THEN 0
                            ELSE LEAST(p.spread_cnt, CEIL(p.spread_cnt * 13.0 / 22.0)::int)
                        END AS pre_cnt,
                        GREATEST(
                            0,
                            p.spread_cnt - CASE
                                WHEN p.spread_cnt <= 0 THEN 0
                                ELSE LEAST(p.spread_cnt, CEIL(p.spread_cnt * 13.0 / 22.0)::int)
                            END
                        ) AS post_cnt,
                        p.rn - p.oct_cnt AS nov_rn
                    FROM partitioned p
                ),
                slots AS (
                    SELECT
                        b.order_id,
                        b.old_created_at,
                        b.old_paid_at,
                        b.old_refunded_at,
                        CASE
                            WHEN b.rn <= b.oct_cnt THEN '2026-10-20'::date
                            WHEN b.nov_rn <= b.pre_cnt THEN
                                '2026-11-07'::date + CASE
                                    WHEN LEAST(b.pre_cnt, 12) <= 1 THEN 0
                                    ELSE ROUND(((b.nov_rn - 1) % 12) * 11.0 / (LEAST(b.pre_cnt, 12) - 1))::int
                                END
                            WHEN b.nov_rn <= b.pre_cnt + b.peak_cnt THEN '2026-11-20'::date
                            WHEN b.post_cnt = 1 THEN '2026-11-29'::date
                            WHEN b.post_cnt = 2 THEN
                                CASE
                                    WHEN (b.nov_rn - b.pre_cnt - b.peak_cnt - 1) = 0 THEN '2026-11-24'::date
                                    ELSE '2026-11-29'::date
                                END
                            ELSE
                                '2026-11-21'::date + ROUND((((b.nov_rn - b.pre_cnt - b.peak_cnt - 1) % 9) * 8.0) / (LEAST(b.post_cnt, 9) - 1))::int
                        END AS target_date_vn,
                        CASE
                            WHEN b.rn <= b.oct_cnt THEN
                                (ARRAY['09:15:00', '11:40:00', '14:05:00', '16:30:00', '19:50:00'])[b.rn]
                            WHEN b.nov_rn <= b.pre_cnt THEN
                                (ARRAY[
                                    '10:25:00', '13:50:00', '15:15:00', '18:20:00',
                                    '11:05:00', '16:10:00', '09:40:00', '14:35:00',
                                    '17:45:00', '20:15:00', '12:30:00', '19:05:00'
                                ])[((b.nov_rn - 1) % 12) + 1]
                            WHEN b.nov_rn <= b.pre_cnt + b.peak_cnt THEN
                                (ARRAY['09:30:00', '14:15:00', '19:40:00'])[b.nov_rn - b.pre_cnt]
                            ELSE
                                (ARRAY[
                                    '16:45:00', '08:45:00', '11:20:00', '14:55:00',
                                    '19:10:00', '09:50:00', '13:15:00', '17:30:00', '20:25:00'
                                ])[((b.nov_rn - b.pre_cnt - b.peak_cnt - 1) % 9) + 1]
                        END AS slot_time_vn,
                        CASE
                            WHEN b.rn <= b.oct_cnt THEN 0
                            WHEN b.nov_rn <= b.pre_cnt THEN ((b.nov_rn - 1) / 12) * 37
                            WHEN b.nov_rn <= b.pre_cnt + b.peak_cnt THEN 0
                            ELSE ((b.nov_rn - b.pre_cnt - b.peak_cnt - 1) / 9) * 37
                        END AS minute_bump
                    FROM buckets b
                ),
                computed_created AS (
                    SELECT
                        s.*,
                        LEAST(
                            now() - interval '10 minutes',
                            ((s.target_date_vn::text || ' ' ||
                                CASE
                                    WHEN s.target_date_vn = '2026-11-29'::date THEN '08:45:00'
                                    ELSE s.slot_time_vn
                                END || '+07')::timestamptz) + make_interval(mins => s.minute_bump)
                        ) AS new_created_at
                    FROM slots s
                ),
                computed_paid AS (
                    SELECT
                        c.*,
                        CASE
                            WHEN c.old_paid_at IS NOT NULL THEN
                                GREATEST(
                                    c.new_created_at,
                                    LEAST(
                                        now() - interval '2 minutes',
                                        ((c.target_date_vn::text || ' 23:50:00+07')::timestamptz),
                                        c.new_created_at + LEAST(GREATEST(c.old_paid_at - c.old_created_at, interval '2 minutes'), interval '2 hours')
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
                                        now() - interval '1 minute',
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
                FROM temp_order_date_plan p
                WHERE o.id = p.order_id;

                UPDATE order_items oi
                SET created_at = p.new_created_at
                FROM temp_order_date_plan p
                WHERE oi.order_id = p.order_id;

                UPDATE order_financial_events e
                SET occurred_at = CASE
                    WHEN e.kind = 'Receipt' THEN COALESCE(p.new_paid_at, CASE WHEN e.occurred_at IS NOT NULL THEN p.new_created_at ELSE NULL END)
                    WHEN e.kind = 'Refund'  THEN COALESCE(p.new_refunded_at, e.occurred_at)
                    ELSE e.occurred_at
                END
                FROM temp_order_date_plan p
                WHERE e.order_id = p.order_id;

                UPDATE voucher_usages vu
                SET reserved_at = p.new_created_at,
                    expires_at  = CASE WHEN vu.expires_at  IS NOT NULL THEN p.new_created_at + interval '30 minutes' ELSE NULL END,
                    used_at     = CASE WHEN vu.used_at     IS NOT NULL THEN COALESCE(p.new_paid_at, p.new_created_at + interval '5 minutes') ELSE NULL END,
                    released_at = CASE WHEN vu.released_at IS NOT NULL THEN LEAST(now() - interval '1 minute', p.new_created_at + interval '30 minutes') ELSE NULL END
                FROM temp_order_date_plan p
                WHERE vu.order_id = p.order_id;

                UPDATE gifts g
                SET created_at = p.new_created_at,
                    updated_at = p.new_updated_at
                FROM order_items oi
                JOIN temp_order_date_plan p ON p.order_id = oi.order_id
                WHERE g.order_item_id = oi.id;

                UPDATE gift_ai_profiles gap
                SET created_at = p.new_created_at
                FROM gifts g
                JOIN order_items oi ON oi.id = g.order_item_id
                JOIN temp_order_date_plan p ON p.order_id = oi.order_id
                WHERE gap.gift_id = g.id;

                UPDATE gift_media gm
                SET created_at = p.new_created_at
                FROM gifts g
                JOIN order_items oi ON oi.id = g.order_item_id
                JOIN temp_order_date_plan p ON p.order_id = oi.order_id
                WHERE gm.gift_id = g.id;

                DROP TABLE IF EXISTS temp_order_date_plan;
            ");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Intentional no-op: original clustered order timestamps are not reconstructed automatically.
        }
    }
}
