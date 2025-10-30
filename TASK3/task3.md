Ключ отчёта: reports/{version}/{user_id}.json
где version — строка из mart/version.txt (обновляется после ETL).

Старые версии естественно "протухают": у объектов стоит Cache-Control: immutable, max-age=1y, а CDN чистит их по inactive=60m
Пользователь дергает /reports.
Бэкенд читает mart/version.txt из S3.
Ищет ключ reports/{version}/{user}.json.

отдаёт { url: "http://localhost:8088/reports/{version}/{user}.json", cached: true }.

не найден, тогла один раз делает SELECT в CH, кладёт JSON в S3, отдаёт CDN-ссылку { cached: false }.

nginx (порт 8088) кэширует ответ от MinIO; повторные запросы идут в CDN-кэш, не в ClickHouse.