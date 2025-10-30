#!/usr/bin/env bash
set -euo pipefail

# ===== Конфиг, можно переопределять через env =====
: "${PROJECT:=bionicpro}"        # docker compose -p <PROJECT>
: "${COMPOSE:=docker compose}"   # или docker-compose, если старый
: "${CH_SVC:=clickhouse}"        # имя сервиса в compose (у тебя "clickhouse")
: "${CH_DB:=default}"

: "${CH_USER:=airflow}"
: "${CH_PASSWORD:=airflow}"

: "${BOOT_USER:=default}"        # суперюзер ClickHouse
: "${BOOT_PASSWORD:=}"           # у default обычно пусто

# Kafka/Redpanda адрес (внутри docker-сети)
: "${KAFKA_BROKER_LIST:=redpanda:9092}"  # или kafka:9092

# ===== Вспомогательные =====
compose() { ${COMPOSE} -p "${PROJECT}" "$@"; }

_exec() {
  compose exec -T "${CH_SVC}" clickhouse-client \
    --multiquery --format Pretty --database "${CH_DB}" \
    --user "$1" ${2:+--password "$2"} -q "$3"
}

_apply_sql_file() {
  local user="$1" pass="$2" file="$3"
  local sql="$(cat "$file")"
  sql="${sql//\{KAFKA_BROKER_LIST\}/$KAFKA_BROKER_LIST}"
  _exec "$user" "$pass" "$sql"
}

# ===== Проверки =====
echo "==> Проверяем, что проект и сервис доступны: -p ${PROJECT}, svc=${CH_SVC}"
compose ps | sed -n '1,200p' | grep -qi "${CH_SVC}" || {
  echo "Сервис ${CH_SVC} не найден в проекте ${PROJECT}. Запусти его:"
  echo "  ${COMPOSE} -p ${PROJECT} up -d ${CH_SVC}"
  exit 1
}

echo "==> Проверка clickhouse-client как ${BOOT_USER}"
if ! _exec "${BOOT_USER}" "${BOOT_PASSWORD}" "SELECT version();" >/dev/null 2>&1; then
  echo "Не удалось выполнить команду через docker compose exec."
  echo "Попробуем HTTP fallback, чтобы показать точную ошибку…"
  # HTTP fallback (покажет тело ошибки)
  curl -i -sS "http://localhost:8123/?user=${BOOT_USER}&password=${BOOT_PASSWORD}" \
       -H 'Content-Type: text/plain' --data-binary "SELECT version();" | sed -n '1,120p'
  exit 1
fi
echo "OK"

# ===== Роли и права (однократно, если нужно) =====
if [ -z "${SKIP_RBAC:-}" ]; then
  echo "==> Настройка ролей/прав (если ещё нет)"
  _exec "${BOOT_USER}" "${BOOT_PASSWORD}" "
  CREATE ROLE IF NOT EXISTS cdc_admin;
  CREATE USER IF NOT EXISTS ${CH_USER} IDENTIFIED BY '${CH_PASSWORD}';
  GRANT
      CREATE DATABASE, CREATE, SELECT, INSERT, ALTER, SHOW, SYSTEM
  ON *.* TO cdc_admin;
  GRANT cdc_admin TO ${CH_USER};
  "
fi

# ===== Применение схем =====
echo "==> 1/4: databases"
_apply_sql_file "${CH_USER}" "${CH_PASSWORD}" "01_create_db.sql"

echo "==> 2/4: Kafka sources (broker: ${KAFKA_BROKER_LIST})"
_apply_sql_file "${CH_USER}" "${CH_PASSWORD}" "02_sources_kafka.sql"

echo "==> 3/4: DDS и Materialized Views"
_apply_sql_file "${CH_USER}" "${CH_PASSWORD}" "03_dds_and_mv.sql"

echo "==> 4/4: MART"
_apply_sql_file "${CH_USER}" "${CH_PASSWORD}" "04_mart.sql"

echo "==> Sanity checks"
_exec "${CH_USER}" "${CH_PASSWORD}" "
SELECT 'customers_dds' AS t, count() FROM dds.customers;
SELECT 'orders_dds'    AS t, count() FROM dds.orders;
SELECT 'mart_rows'     AS t, count() FROM mart.customer_orders;
"

echo "==> DONE"
