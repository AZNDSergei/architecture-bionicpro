Файлы в директории airflow, airflow-db-data
- `docker-compose.airflow-clickhouse.yaml` 
- `init/crm_init.sql`
- `airflow/dags/etl_crm_clickhouse.py` 
- `airflow/dags/data/telemetry_events.csv`

1. Start services:
   ```bash
   docker compose -f docker-compose.airflow-clickhouse.yaml up -d
   ```
2. Open Airflow at http://localhost:8080 : admin/admin

3. Verify in ClickHouse (optional):
   ```bash
   docker exec -it clickhouse clickhouse-client -q "SELECT * FROM mart_user_metrics ORDER BY user_id LIMIT 10"
   ```
```sql
SELECT *
FROM mart_user_metrics
WHERE user_id = {user_id:String};
```
