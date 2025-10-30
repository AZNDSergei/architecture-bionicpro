Файл со скриптами для локальных тестов, которые были использованы + вывод

curl -sS http://localhost:8083/connectors/crm-postgres-connector/status | jq

$ curl -sS -X POST -H "Content-Type: application/json" \
  --data @debezium/connector-crm.json \
  http://localhost:8083/connectors
  
  Вывод:
{"name":"crm-postgres-connector","config":{"connector.class":"io.debezium.connec
tor.postgresql.PostgresConnector","database.hostname":"crm_db","database.port":"
5432","database.user":"crm_user","database.password":"crm_pass","database.dbname
":"crm","plugin.name":"pgoutput","publication.name":"crm_pub","table.include.lis
t":"public.customers,public.orders","topic.prefix":"crm","slot.name":"debezium_c
rm_slot","decimal.handling.mode":"string","tombstones.on.delete":"false","snapsh
ot.mode":"initial","snapshot.fetch.size":"1024","transforms":"unwrap,addmeta","t
ransforms.unwrap.type":"io.debezium.transforms.ExtractNewRecordState","transform
s.unwrap.drop.tombstones":"false","transforms.unwrap.delete.handling.mode":"rewr
ite","transforms.unwrap.add.fields":"op,ts_ms","transforms.addmeta.type":"org.ap
ache.kafka.connect.transforms.InsertField$Value","transforms.addmeta.static.fiel
d":"__source","transforms.addmeta.static.value":"crm","name":"crm-postgres-conne
ctor"},"tasks":[],"type":"source"}

resuw@DESKTOP ..w/projects/architecture-bionicpro (main)

$ curl -sS http://localhost:8083/connectors/crm-postgres-connector/status | jq
{
  "name": "crm-postgres-connector",
  "connector": {
    "state": "RUNNING",
    "worker_id": "172.18.0.16:8083"
  },
  "tasks": [
    {
      "id": 0,
      "state": "RUNNING",
      "worker_id": "172.18.0.16:8083"
    }
  ],
  "type": "source"
}

PROJECT=bionicpro KAFKA_BROKER_LIST=kafka:9092 BOOT_USER=airflow BOOT_PASSWORD=airflow CH_USER=airflow CH_PASSWORD=airflow bash apply_clickhouse_cdc.sh

Статус коннектора и снапшота:
curl -sS http://localhost:8083/connectors/crm-postgres-connector/status | jq
curl -sS http://localhost:8083/connectors/crm-postgres-connector | jq '.config'

# список топиков
docker compose -p bionicpro exec -T kafka \
  bash -lc "/opt/kafka/bin/kafka-topics.sh --bootstrap-server kafka:9092 --list | grep crm.public"

# посмотреть несколько сообщений (каждую команду заверши Ctrl+C после 1-2 сообщений)
docker compose -p bionicpro exec -T kafka \
  bash -lc "/opt/kafka/bin/kafka-console-consumer.sh --bootstrap-server kafka:9092 --topic crm.public.customers --from-beginning --max-messages 1"

docker compose -p bionicpro exec -T kafka \
  bash -lc "/opt/kafka/bin/kafka-console-consumer.sh --bootstrap-server kafka:9092 --topic crm.public.orders --from-beginning --max-messages 1"

Создание источника CDC и MV mapping:
docker compose -p bionicpro exec -T clickhouse clickhouse-client --user airflow --password airflow --multiquery -q "
DROP VIEW IF EXISTS cdc.mv_customers_to_dds;
DROP VIEW IF EXISTS cdc.mv_orders_to_dds;
DROP TABLE IF EXISTS cdc.kafka_customers;
DROP TABLE IF EXISTS cdc.kafka_orders;

CREATE TABLE cdc.kafka_customers
(
    external_user_id String,
    full_name        String,
    email            String,
    segment          Nullable(String),
    op               LowCardinality(String),
    ts_ms            UInt64
)
ENGINE = Kafka
SETTINGS
    kafka_broker_list = 'kafka:9092',
    kafka_topic_list  = 'crm.public.customers',
    kafka_group_name  = 'ch_cdc_customers_v3',
    kafka_format      = 'JSONEachRow',
    kafka_num_consumers = 1;

CREATE MATERIALIZED VIEW cdc.mv_customers_to_dds
TO dds.customers
AS
SELECT
    external_user_id                                   AS user_id,
    full_name,
    email,
    segment,
    multiIf(op='d', 1, 0)                              AS is_deleted,
    ts_ms
FROM cdc.kafka_customers;

CREATE TABLE cdc.kafka_orders
(
    id           String,
    customer_id  String,
    product_model String,
    price_rub    String,
    status       String,
    ordered_at   String,
    op           LowCardinality(String),
    ts_ms        UInt64
)
ENGINE = Kafka
SETTINGS
    kafka_broker_list = 'kafka:9092',
    kafka_topic_list  = 'crm.public.orders',
    kafka_group_name  = 'ch_cdc_orders_v3',
    kafka_format      = 'JSONEachRow',
    kafka_num_consumers = 1;

CREATE MATERIALIZED VIEW cdc.mv_orders_to_dds
TO dds.orders
AS
SELECT
    id                                                AS order_id,
    customer_id                                       AS user_id,   
    toFloat64OrNull(price_rub)                        AS amount,
    parseDateTimeBestEffortOrNull(ordered_at)         AS created_at,
    multiIf(op='d', 1, 0)                             AS is_deleted,
    ts_ms
FROM cdc.kafka_orders;
"


Тест запуска pgSQL->Debezium->Clickhouse
id пользователя из моего ycloud
docker compose -p bionicpro exec -T crm_db psql -U crm_user -d crm <<'SQL'
WITH up AS (
  INSERT INTO public.customers(external_user_id, full_name, email, segment, created_at)
  VALUES ('resuwenishe140', 'Test User CDC', 'cdc_user@example.com', 'A', now())
  ON CONFLICT (external_user_id) DO UPDATE
    SET full_name=EXCLUDED.full_name,
        email=EXCLUDED.email,
        segment=EXCLUDED.segment
  RETURNING external_user_id
)
SELECT 1;
INSERT INTO public.orders(customer_id, product_model, price_rub, status, ordered_at)
VALUES ((SELECT id FROM public.customers WHERE external_user_id='resuwenishe140' LIMIT 1),
        'Model Z', 9999.50, 'paid', now());
SQL
