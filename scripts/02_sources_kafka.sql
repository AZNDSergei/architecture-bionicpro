CREATE TABLE IF NOT EXISTS cdc.kafka_customers
(
  user_id String,
  full_name String,
  email String,
  segment Nullable(String),
  op LowCardinality(String),
  ts_ms UInt64
)
ENGINE = Kafka
SETTINGS
  kafka_broker_list = '{KAFKA_BROKER_LIST}',
  kafka_topic_list = 'crm.public.customers',
  kafka_group_name = 'ch_cdc_customers_v1',
  kafka_format = 'JSONEachRow',
  kafka_num_consumers = 1,
  kafka_handle_error_mode = 'stream';

CREATE TABLE IF NOT EXISTS cdc.kafka_orders
(
  order_id String,
  user_id String,
  amount Float64,
  created_at DateTime,
  op LowCardinality(String),
  ts_ms UInt64
)
ENGINE = Kafka
SETTINGS
  kafka_broker_list = '{KAFKA_BROKER_LIST}',
  kafka_topic_list = 'crm.public.orders',
  kafka_group_name = 'ch_cdc_orders_v1',
  kafka_format = 'JSONEachRow',
  kafka_num_consumers = 1,
  kafka_handle_error_mode = 'stream';
