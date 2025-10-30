CREATE TABLE IF NOT EXISTS dds.customers
(
  user_id String,
  full_name String,
  email String,
  segment Nullable(String),
  is_deleted UInt8 DEFAULT 0,
  ts_ms UInt64
)
ENGINE = ReplacingMergeTree(ts_ms)
ORDER BY (user_id);

CREATE MATERIALIZED VIEW IF NOT EXISTS cdc.mv_customers_to_dds
TO dds.customers AS
SELECT
  user_id,
  full_name,
  email,
  segment,
  (op = 'd')::UInt8 AS is_deleted,
  ts_ms
FROM cdc.kafka_customers;

CREATE TABLE IF NOT EXISTS dds.orders
(
  order_id String,
  user_id String,
  amount Float64,
  created_at DateTime,
  is_deleted UInt8 DEFAULT 0,
  ts_ms UInt64
)
ENGINE = ReplacingMergeTree(ts_ms)
ORDER BY (order_id);

CREATE MATERIALIZED VIEW IF NOT EXISTS cdc.mv_orders_to_dds
TO dds.orders AS
SELECT
  order_id,
  user_id,
  amount,
  created_at,
  (op = 'd')::UInt8 AS is_deleted,
  ts_ms
FROM cdc.kafka_orders;
