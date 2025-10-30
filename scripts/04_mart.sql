CREATE TABLE IF NOT EXISTS mart.customer_orders
ENGINE = MergeTree
ORDER BY (user_id) AS
SELECT
  c.user_id,
  anyLast(c.full_name) AS full_name,
  anyLast(c.email)     AS email,
  anyLast(c.segment)   AS segment,
  countIf(o.order_id, o.is_deleted = 0
          AND o.created_at >= now() - INTERVAL 90 DAY) AS orders_cnt_90d,
  sumIf(o.amount, o.is_deleted = 0
        AND o.created_at >= now() - INTERVAL 90 DAY)   AS revenue_90d
FROM dds.customers c
LEFT JOIN dds.orders o USING (user_id)
WHERE c.is_deleted = 0
GROUP BY c.user_id;
