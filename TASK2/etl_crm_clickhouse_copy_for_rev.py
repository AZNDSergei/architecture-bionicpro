
from datetime import datetime, timedelta
from airflow import DAG
from airflow.operators.python import PythonOperator
from airflow.utils.trigger_rule import TriggerRule

import os, io, time, json, pathlib
import urllib.request, urllib.parse
from typing import Iterable, List, Tuple, Dict, Any

CH_INTERNAL = os.getenv("CH_INTERNAL", "http://clickhouse:8123")
CH_HOST     = os.getenv("CH_HOST",     "http://host.docker.internal:8123")
CH_DB       = os.getenv("CH_DB",       "default")
CH_USER     = os.getenv("CH_USER",     "airflow")
CH_PASSWORD = os.getenv("CH_PASSWORD", "airflow")

CRM_HOST     = os.getenv("CRM_HOST", "crm_db")
CRM_PORT     = int(os.getenv("CRM_PORT", "5432"))
CRM_DB       = os.getenv("CRM_DB", "crm")
CRM_USER     = os.getenv("CRM_USER", "crm_user")
CRM_PASSWORD = os.getenv("CRM_PASSWORD", "crm_pass")

CSV_PATH = os.getenv("TELEMETRY_CSV", "/opt/airflow/dags/data/telemetry_events.csv")
CSV_REQUIRED_COLUMNS = [
    "event_time","user_id","movement","latency_ms","signal_quality","noise_level",
    "battery_soc","actuator_temp","esp32_fw","app_overrides","realtime_enabled"
]

DDL_MAP: Dict[str, str] = {
    "raw_crm_customers": """
        CREATE TABLE IF NOT EXISTS raw_crm_customers
        (external_user_id String, full_name String, email String, segment String, created_at DateTime)
        ENGINE=MergeTree ORDER BY (external_user_id)
    """,
    "raw_crm_orders": """
        CREATE TABLE IF NOT EXISTS raw_crm_orders
        (external_user_id String, product_model String, price_rub Float64, status String, ordered_at DateTime)
        ENGINE=MergeTree ORDER BY (external_user_id, ordered_at)
    """,
    "raw_crm_prostheses": """
        CREATE TABLE IF NOT EXISTS raw_crm_prostheses
        (external_user_id String, serial_no String, model String, is_active UInt8, activated_at DateTime, firmware_version String)
        ENGINE=MergeTree ORDER BY (external_user_id, activated_at)
    """,
    "raw_crm_fittings": """
        CREATE TABLE IF NOT EXISTS raw_crm_fittings
        (external_user_id String, prosthesis_serial String, fitted_at DateTime)
        ENGINE=MergeTree ORDER BY (external_user_id, fitted_at)
    """,
    "raw_crm_tuning_sessions": """
        CREATE TABLE IF NOT EXISTS raw_crm_tuning_sessions
        (external_user_id String, prosthesis_serial String, tuned_at DateTime)
        ENGINE=MergeTree ORDER BY (external_user_id, tuned_at)
    """,
    "raw_telemetry_events": """
        CREATE TABLE IF NOT EXISTS raw_telemetry_events
        (event_time DateTime, user_id String, movement String, latency_ms Float64, signal_quality Float64,
         noise_level Float64, battery_soc Float64, actuator_temp Float64, esp32_fw String,
         app_overrides UInt8, realtime_enabled UInt8)
        ENGINE=MergeTree ORDER BY (user_id, event_time)
    """,
    "mart_user_report": """
        CREATE TABLE IF NOT EXISTS mart_user_report
        (user_id String, full_name String, email String, segment String, product_model String, last_ordered_at DateTime,
         active_prosthesis UInt8, fittings_count_30d UInt64, tune_sessions_90d UInt64, last_tune_ts DateTime,
         events_cnt_24h UInt64, latency_p95_24h Float64, signal_quality_avg_24h Float64, battery_avg_soc_24h Float64,
         realtime_enabled_share Float64, last_fw_version String, last_event_ts DateTime)
        ENGINE=MergeTree ORDER BY (user_id)
    """,
}

def _first_alive_clickhouse(max_wait=60, sleep=2) -> str:
    last_err = None
    for base in (CH_INTERNAL, CH_HOST):
        deadline = time.time() + max_wait
        while time.time() < deadline:
            try:
                u = f"{base}/?user={CH_USER}&password={CH_PASSWORD}&query=SELECT%201"
                if urllib.request.urlopen(u, timeout=5).read().decode().strip() == "1":
                    return base
            except Exception as e:
                last_err = e
            time.sleep(sleep)
    raise RuntimeError(f"ClickHouse HTTP недоступен; последняя ошибка: {last_err}")

def _http_with_body_err(e: Exception) -> str:
    try:
        if hasattr(e, "read"):
            return e.read().decode(errors="ignore")
    except Exception:
        pass
    return str(e)

def _ch_get(base: str, sql: str, timeout=12, tries=3, sleep=2) -> str:
    q = urllib.parse.quote(sql)
    url = f"{base}/?user={CH_USER}&password={CH_PASSWORD}&database={CH_DB}&query={q}"
    last = None
    for _ in range(tries):
        try:
            return urllib.request.urlopen(url, timeout=timeout).read().decode()
        except Exception as e:
            last = e
            time.sleep(sleep)
    raise RuntimeError(f"CH GET failed: {sql[:120]}..., err={_http_with_body_err(last)}")

def _ch_post_sql(base: str, sql: str, timeout=20, tries=4, sleep=2):
    url = f"{base}/?database={urllib.parse.quote(CH_DB)}&user={urllib.parse.quote(CH_USER)}&password={urllib.parse.quote(CH_PASSWORD)}"
    data = sql.encode("utf-8")
    last = None
    for attempt in range(1, tries + 1):
        try:
            req = urllib.request.Request(url, data=data, method="POST")
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                return resp.read().decode()
        except Exception as e:
            last = e
            print(f"[DDL POST] attempt {attempt}/{tries} failed: {_http_with_body_err(e)}")
            time.sleep(sleep)
    raise RuntimeError(f"CH POST failed: {sql[:100]}..., err={_http_with_body_err(last)}")

def _ch_post_jsoneachrow(base: str, table: str, rows: Iterable[Dict[str, Any]], chunk_size=5000, timeout=30):
    insert_sql = f"INSERT INTO {table} FORMAT JSONEachRow"
    url = (f"{base}/?user={CH_USER}&password={CH_PASSWORD}"
           f"&database={CH_DB}&query={urllib.parse.quote(insert_sql)}")

    buf = io.StringIO()
    cnt = 0

    def _flush():
        nonlocal buf
        if buf.tell() == 0:
            return
        body = buf.getvalue().encode("utf-8")
        last = None
        for _ in range(4):
            try:
                req = urllib.request.Request(url, data=body, method="POST")
                urllib.request.urlopen(req, timeout=timeout).read()
                break
            except Exception as e:
                last = e
                time.sleep(2)
        else:
            raise RuntimeError(f"INSERT failed into {table}: {_http_with_body_err(last)}")
        buf = io.StringIO()

    for r in rows:
        buf.write(json.dumps(r, ensure_ascii=False)); buf.write("\n")
        cnt += 1
        if cnt % chunk_size == 0:
            _flush()
    _flush()

def _safe_reset_table(base: str, table: str):
    try:
        _ch_post_sql(base, f"TRUNCATE TABLE {table}")
        print(f"[TRUNCATE OK] {table}")
        return
    except Exception as e1:
        print(f"[TRUNCATE failed] {table}: {_http_with_body_err(e1)}")
    try:
        _ch_post_sql(base, f"ALTER TABLE {table} DELETE WHERE 1")
        print(f"[ALTER DELETE OK] {table}")
        return
    except Exception as e2:
        print(f"[ALTER DELETE failed] {table}: {_http_with_body_err(e2)}")
    ddl = DDL_MAP.get(table)
    if not ddl:
        raise RuntimeError(f"Нет DDL для {table}, не могу выполнить Drop & Recreate")
    _ch_post_sql(base, f"DROP TABLE IF EXISTS {table}")
    _ch_post_sql(base, ddl)
    print(f"[DROP & CREATE OK] {table}")

def create_clickhouse_objects(**_):
    base = _first_alive_clickhouse()
    errors = []
    for tbl, ddl in DDL_MAP.items():
        try:
            _ch_post_sql(base, " ".join(ddl.split()), timeout=25)
        except Exception as e:
            errors.append(f"{tbl}: {e}")
    if errors:
        raise RuntimeError("Some DDLs failed:\n- " + "\n- ".join(errors))
    return "DDL OK"

def extract_crm_to_clickhouse(**_):
    try:
        import psycopg2
    except Exception as e:
        raise RuntimeError("Нет psycopg2. Установите: pip install psycopg2-binary "
                           "или _PIP_ADDITIONAL_REQUIREMENTS=psycopg2-binary") from e

    base = _first_alive_clickhouse()

    pg = psycopg2.connect(host=CRM_HOST, port=CRM_PORT, dbname=CRM_DB, user=CRM_USER, password=CRM_PASSWORD)
    cur = pg.cursor()

    for tbl in ("customers","orders","prostheses","fittings","ml_tuning_sessions"):
        cur.execute("SELECT to_regclass(%s)", (tbl,))
        if cur.fetchone()[0] is None:
            raise RuntimeError(f"В CRM отсутствует таблица: {tbl}.")

    cur.execute("SELECT external_user_id, full_name, email, segment, created_at FROM customers;")
    customers = cur.fetchall()

    cur.execute("""
        SELECT c.external_user_id, o.product_model, o.price_rub::float, o.status, o.ordered_at
        FROM orders o JOIN customers c ON c.id=o.customer_id;
    """)
    orders = cur.fetchall()

    cur.execute("""
        SELECT c.external_user_id, p.serial_no, p.model, (p.is_active::int), p.activated_at, p.firmware_version
        FROM prostheses p JOIN customers c ON c.id=p.customer_id;
    """)
    prostheses = cur.fetchall()

    cur.execute("""
        SELECT c.external_user_id, p.serial_no, f.fitted_at
        FROM fittings f 
        JOIN customers c ON c.id=f.customer_id
        JOIN prostheses p ON p.id=f.prosthesis_id;
    """)
    fittings = cur.fetchall()

    cur.execute("""
        SELECT c.external_user_id, p.serial_no, t.tuned_at
        FROM ml_tuning_sessions t
        JOIN customers c ON c.id=t.customer_id
        JOIN prostheses p ON p.id=t.prosthesis_id;
    """)
    tuning = cur.fetchall()

    cur.close(); pg.close()

    for tbl in ["raw_crm_customers","raw_crm_orders","raw_crm_prostheses","raw_crm_fittings","raw_crm_tuning_sessions"]:
        _safe_reset_table(base, tbl)

    def rows_dicts(cols: List[str], rows: List[Tuple]) -> Iterable[Dict[str, Any]]:
        from datetime import timezone
        for r in rows:
            obj: Dict[str, Any] = {}
            for i, c in enumerate(cols):
                v = r[i]
                if hasattr(v, "isoformat"):
                    try:
                        if getattr(v, "tzinfo", None) is not None:
                            v = v.astimezone(timezone.utc).replace(tzinfo=None)
                        v = v.replace(microsecond=0)
                        v = v.strftime("%Y-%m-%d %H:%M:%S")
                    except Exception:
                        v = str(v)
                obj[c] = v
            yield obj

    _ch_post_jsoneachrow(base, "raw_crm_customers", rows_dicts(
        ["external_user_id","full_name","email","segment","created_at"], customers))

    _ch_post_jsoneachrow(base, "raw_crm_orders", rows_dicts(
        ["external_user_id","product_model","price_rub","status","ordered_at"], orders))

    _ch_post_jsoneachrow(base, "raw_crm_prostheses", rows_dicts(
        ["external_user_id","serial_no","model","is_active","activated_at","firmware_version"], prostheses))

    _ch_post_jsoneachrow(base, "raw_crm_fittings", rows_dicts(
        ["external_user_id","prosthesis_serial","fitted_at"], fittings))

    _ch_post_jsoneachrow(base, "raw_crm_tuning_sessions", rows_dicts(
        ["external_user_id","prosthesis_serial","tuned_at"], tuning))

def load_telemetry_csv(**_):
    try:
        import pandas as pd
        import numpy as np
    except Exception as e:
        raise RuntimeError("Нет pandas. Установите: pip install pandas "
                           "или _PIP_ADDITIONAL_REQUIREMENTS=pandas") from e

    base = _first_alive_clickhouse()

    p = pathlib.Path(CSV_PATH)
    if not p.exists():
        raise RuntimeError(f"CSV не найден: {CSV_PATH}")

    df = pd.read_csv(
        CSV_PATH,
        comment="#",
        skip_blank_lines=True,
        dtype=str,     
        engine="python" 
    )

    df = df[df["event_time"] != "event_time"]
    missing = [c for c in CSV_REQUIRED_COLUMNS if c not in df.columns]
    if missing:
        raise RuntimeError(f"В CSV отсутствуют колонки: {missing}. Ожидались: {CSV_REQUIRED_COLUMNS}")

    df["event_time"] = pd.to_datetime(df["event_time"], utc=True, errors="coerce").dt.tz_convert(None)
    num_cols = ["latency_ms","signal_quality","noise_level","battery_soc","actuator_temp"]
    for c in num_cols:
        df[c] = pd.to_numeric(df[c], errors="coerce")
    for c in ["app_overrides","realtime_enabled"]:
        df[c] = pd.to_numeric(df[c], errors="coerce").astype("Int64")

    df = df.dropna(subset=["event_time","user_id"] + num_cols)

    _safe_reset_table(base, "raw_telemetry_events")

    def df_rows() -> Iterable[Dict[str, Any]]:
        for row in df.itertuples(index=False):
            evt = row.event_time.replace(microsecond=0)
            yield {
                "event_time": evt.strftime("%Y-%m-%d %H:%M:%S"),
                "user_id": str(row.user_id),
                "movement": str(row.movement),
                "latency_ms": float(row.latency_ms),
                "signal_quality": float(row.signal_quality),
                "noise_level": float(row.noise_level),
                "battery_soc": float(row.battery_soc),
                "actuator_temp": float(row.actuator_temp),
                "esp32_fw": str(row.esp32_fw),
                "app_overrides": int(row.app_overrides) if pd.notna(row.app_overrides) else 0,
                "realtime_enabled": int(row.realtime_enabled) if pd.notna(row.realtime_enabled) else 0,
            }

    _ch_post_jsoneachrow(base, "raw_telemetry_events", df_rows(), chunk_size=10000)

def publish_mart_version(**_):
    import urllib.request, urllib.parse, time
    
    base_url = os.getenv("BACKEND_ADMIN_URL", "http://bionicpro-auth:8001/admin/mart/version")
    token = os.getenv("ADMIN_TOKEN", "supersecret")

    now = datetime.utcnow().replace(minute=0, second=0, microsecond=0)
    version = now.strftime("%Y-%m-%dT%H:00:00Z")

    url = f"{base_url}?{urllib.parse.urlencode({'v': version})}"
    headers = {"Authorization": f"Bearer {token}"}

    last_err = None
    for attempt in range(1, 5):
        try:
            req = urllib.request.Request(url, method="POST", headers=headers)
            with urllib.request.urlopen(req, timeout=10) as resp:
                body = resp.read().decode()
                if resp.status >= 300:
                    raise RuntimeError(f"HTTP {resp.status} {body}")
                print(f"[publish_mart_version] OK v={version} body={body}")
                return
        except Exception as e:
            last_err = e
            print(f"[publish_mart_version] attempt {attempt}/4 failed: {e}")
            time.sleep(2)

    raise RuntimeError(f"publish_mart_version failed: {last_err}")




t4 = PythonOperator(
    task_id="publish_mart_version",
    python_callable=publish_mart_version,
    execution_timeout=timedelta(minutes=1),
)

def build_mart(**_):
    base = _first_alive_clickhouse()
    _safe_reset_table(base, "mart_user_report")
    _ch_post_sql(base, """
        INSERT INTO mart_user_report
        WITH
            now() AS ts_now,
            (ts_now - INTERVAL 1 DAY) AS ts_24h,
            (ts_now - INTERVAL 30 DAY) AS ts_30d,
            (ts_now - INTERVAL 90 DAY) AS ts_90d,

            telem_24h AS (
                SELECT
                    user_id,
                    count() AS events_cnt_24h,
                    quantileExact(0.95)(latency_ms) AS latency_p95_24h,
                    avg(signal_quality) AS signal_quality_avg_24h,
                    avg(battery_soc) AS battery_avg_soc_24h,
                    avg(realtime_enabled) AS realtime_enabled_share,
                    argMax(esp32_fw, event_time) AS last_fw_version,
                    max(event_time) AS last_event_ts
                FROM raw_telemetry_events
                WHERE event_time >= ts_24h
                GROUP BY user_id
            ),
            last_order AS (
                SELECT
                    external_user_id AS user_id,
                    argMax(product_model, ordered_at) AS product_model,
                    max(ordered_at) AS last_ordered_at
                FROM raw_crm_orders
                GROUP BY external_user_id
            ),
            active_prosthesis AS (
                SELECT external_user_id AS user_id, max(is_active) AS active_prosthesis
                FROM raw_crm_prostheses
                GROUP BY external_user_id
            ),
            fittings_30d AS (
                SELECT external_user_id AS user_id, countIf(fitted_at >= ts_30d) AS fittings_count_30d
                FROM raw_crm_fittings
                GROUP BY external_user_id
            ),
            tuning_90d AS (
                SELECT external_user_id AS user_id, countIf(tuned_at >= ts_90d) AS tune_sessions_90d,
                       max(tuned_at) AS last_tune_ts
                FROM raw_crm_tuning_sessions
                GROUP BY external_user_id
            )

        SELECT
            c.external_user_id     AS user_id,
            c.full_name,
            c.email,
            c.segment,
            lo.product_model,
            lo.last_ordered_at,
            ap.active_prosthesis,
            f30.fittings_count_30d,
            t90.tune_sessions_90d,
            t90.last_tune_ts,
            t24.events_cnt_24h,
            t24.latency_p95_24h,
            t24.signal_quality_avg_24h,
            t24.battery_avg_soc_24h,
            t24.realtime_enabled_share,
            t24.last_fw_version,
            t24.last_event_ts
        FROM raw_crm_customers c
        LEFT JOIN last_order lo ON lo.user_id = c.external_user_id
        LEFT JOIN active_prosthesis ap ON ap.user_id = c.external_user_id
        LEFT JOIN fittings_30d f30 ON f30.user_id = c.external_user_id
        LEFT JOIN tuning_90d t90 ON t90.user_id = c.external_user_id
        LEFT JOIN telem_24h t24 ON t24.user_id = c.external_user_id
        ORDER BY user_id
    """, timeout=60)

# ---------------- ОПРЕДЕЛЕНИЕ DAG ----------------

default_args = {
    "owner": "analytics",
    "depends_on_past": False,
    "email_on_failure": False,
    "email_on_retry": False,
    "retries": 0,
    "retry_delay": timedelta(minutes=2),
}

with DAG(
    dag_id="etl_bionicpro_crm_telemetry_to_mart",
    default_args=default_args,
    start_date=datetime(2025, 10, 1),
    schedule="0 * * * *",
    catchup=False,
    max_active_runs=1,
    max_active_tasks=2,
    tags=["etl","bionicpro","clickhouse","mart","crm","telemetry"],
) as dag:

    t0 = PythonOperator(
        task_id="create_clickhouse_objects",
        python_callable=create_clickhouse_objects,
        execution_timeout=timedelta(minutes=5),
    )
    t1 = PythonOperator(
        task_id="extract_crm_to_clickhouse",
        python_callable=extract_crm_to_clickhouse,
        execution_timeout=timedelta(minutes=5),
    )
    t2 = PythonOperator(
        task_id="load_telemetry_csv",
        python_callable=load_telemetry_csv,
        execution_timeout=timedelta(minutes=5),
    )
    t3 = PythonOperator(
        task_id="build_mart_user_report",
        python_callable=build_mart,
        trigger_rule=TriggerRule.ALL_SUCCESS,
        execution_timeout=timedelta(minutes=5),
    )

    t0 >> [t1, t2] >> t3 >> t4
